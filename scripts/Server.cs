using Godot;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text;

public partial class Server : Node
{
    private ENetMultiplayerPeer _peer = new ENetMultiplayerPeer();
    private Node2D _tableInstance;
    private List<long> _playerIds = new List<long>();
    private Dictionary<long, int> _authenticatedPlayers = new Dictionary<long, int>(); // PeerID -> TeamID
    private Dictionary<long, string> _pendingAuthentications = new Dictionary<long, string>();
    private Dictionary<long, string> _authenticatedUserIds = new Dictionary<long, string>();
    private int _currentTurnPlayerId = 0;
    private bool _isGameOver = false; // Oyunun bittiğini takip etmek için
    private string _gameServerKey = "";
    private bool _resultReportInFlight;
    private bool _resultReported;

    // KRİTİK: Vuruşu başlatan topun adını burada tutuyoruz
    private string _currentAttackerBallName = "";
    private readonly HashSet<string> _comboTargetsHitThisShot = new HashSet<string>(StringComparer.Ordinal);
    private int _comboCount;

    // GÜVENLIK: Per-turn vuruş hakkı ve network tick rate
    private Dictionary<long, bool> _hasShotThisTurn = new Dictionary<long, bool>();
    private float _positionUpdateTimer = 0f;
    private const float POSITION_UPDATE_INTERVAL = 1f / 20f; // 20 Hz (50ms)
    private const float TURN_DURATION_SECONDS = 45f;
    private float _turnTimeRemaining = TURN_DURATION_SECONDS;
    private bool _turnTimerActive;
    private bool _matchHasStarted;
    private int _lastTurnTimerBroadcast = -1;

    // KALE CANLARI VE COOLDOWN
    private int _radiantHealth = 100;
    private int _direHealth = 100;
    private List<string> _castleHitCooldown = new List<string>();

    // Bu turda zaten yetenek kullanmış olan toplar
    private HashSet<string> _abilityUsedThisTurn = new HashSet<string>();
    private bool _serverStarted;

    public bool SetGameServerKey(string key)
    {
        _gameServerKey = ServerCredentialPolicy.IsValidGameServerKey(key) ? key : "";
        return !string.IsNullOrEmpty(_gameServerKey);
    }

    private Dictionary<int, string> runeMap = new Dictionary<int, string> {
        {0, "health"},
        {1, "lighting"},
        {2, "trap"},
        {3, "water"},
        {4, "banana"},
        {5, "dice"}
    };

    [Rpc(MultiplayerApi.RpcMode.AnyPeer)]
    public void AuthenticateOnServer(string joinTicket)
    {
        long senderId = Multiplayer.GetRemoteSenderId();
        if (senderId <= 0 || string.IsNullOrWhiteSpace(joinTicket))
        {
            RejectPeer(senderId, "Missing match ticket.");
            return;
        }

        if (_authenticatedPlayers.ContainsKey(senderId) || _pendingAuthentications.ContainsKey(senderId))
            return;

        if (GlobalData.Instance.ActiveMatch == null)
        {
            _pendingAuthentications[senderId] = joinTicket;
            GD.Print($"[SERVER-AUTH] Peer {senderId} is waiting for match data.");
            return;
        }

        ValidateJoinTicket(senderId, joinTicket);
    }

    public void ProcessPendingAuthentications()
    {
        if (GlobalData.Instance.ActiveMatch == null) return;

        var pending = new List<KeyValuePair<long, string>>(_pendingAuthentications);
        _pendingAuthentications.Clear();
        foreach (var item in pending)
            ValidateJoinTicket(item.Key, item.Value);
    }

    private void ValidateJoinTicket(long peerId, string joinTicket)
    {
        string matchId = GlobalData.Instance.ActiveMatch?.matchId ?? "";
        if (string.IsNullOrWhiteSpace(matchId))
        {
            RejectPeer(peerId, "Match data is unavailable.");
            return;
        }

        var request = new HttpRequest();
        AddChild(request);
        string requestJson = JsonSerializer.Serialize(new { matchId, joinTicket });
        string[] headers = { "Content-Type: application/json" };
        request.RequestCompleted += (result, responseCode, responseHeaders, body) =>
        {
            try
            {
                if (result != (long)HttpRequest.Result.Success || responseCode != 200)
                {
                    RejectPeer(peerId, $"Backend rejected game ticket (HTTP {responseCode}).");
                    return;
                }

                using JsonDocument doc = JsonDocument.Parse(body);
                JsonElement root = doc.RootElement;
                string userId = root.GetProperty("userId").GetString() ?? "";
                int teamId = root.GetProperty("teamId").GetInt32();
                AuthenticatePeer(peerId, userId, teamId);
            }
            catch (Exception e)
            {
                GD.PrintErr("[SERVER-AUTH] Ticket validation response could not be read: " + e.Message);
                RejectPeer(peerId, "Invalid ticket validation response.");
            }
            finally
            {
                request.QueueFree();
            }
        };

        Error error = BackendApiTransport.Request(request, "api/match/validate-game-ticket",
                headers, HttpClient.Method.Post, requestJson);
        if (error != Error.Ok)
        {
            request.QueueFree();
            RejectPeer(peerId, "Could not contact the authentication service.");
        }
    }

    private void AuthenticatePeer(long peerId, string userId, int teamId)
    {
        if (teamId < 0 || teamId > 1 || string.IsNullOrWhiteSpace(userId))
        {
            RejectPeer(peerId, $"Invalid ticket identity/team from API (userId='{userId}', teamId={teamId}).");
            return;
        }

        long previousPeerId = 0;
        foreach (var entry in _authenticatedUserIds)
        {
            if (entry.Value == userId) { previousPeerId = entry.Key; break; }
        }
        if (previousPeerId > 0 && previousPeerId != peerId)
        {
            if (Multiplayer.MultiplayerPeer is ENetMultiplayerPeer oldPeer)
                oldPeer.DisconnectPeer((int)previousPeerId);
            RemovePeerState(previousPeerId);
            GD.Print($"[SERVER] {userId} eski bağlantısı kapatıldı; reconnect kabul ediliyor.");
        }

        if (_authenticatedPlayers.Count >= 2 || _authenticatedPlayers.ContainsValue(teamId))
        {
            RejectPeer(peerId, $"Seat already occupied (team={teamId}, authenticatedPlayers={_authenticatedPlayers.Count}).");
            return;
        }

        _authenticatedPlayers[peerId] = teamId;
        _authenticatedUserIds[peerId] = userId;
        _hasShotThisTurn[peerId] = false;
        if (_authenticatedPlayers.Count >= 2)
        {
            _matchHasStarted = true;
            TryStartTurnTimer();
        }
        GD.Print($"[SERVER-AUTH] Verified participant {userId} as team {teamId}.");

        var clientNodeAuth = GetParent().GetNodeOrNull<Node>("Client");
        if (clientNodeAuth != null)
        {
            clientNodeAuth.RpcId(peerId, "SetPlayerTeam", teamId);
            clientNodeAuth.RpcId(peerId, "SyncTurn", _currentTurnPlayerId);
        }
        SendMatchSnapshot(peerId);
    }

    private void RejectPeer(long peerId, string reason)
    {
        if (peerId > 0)
        {
            GD.PrintErr($"[SERVER-AUTH] Rejected peer {peerId}: {reason}");
            _pendingAuthentications.Remove(peerId);
            if (Multiplayer.MultiplayerPeer is ENetMultiplayerPeer peer)
                peer.DisconnectPeer((int)peerId);
        }
    }

    public override void _Ready()
    {
        if (!RuntimeMode.IsServer) return;
        _tableInstance = GetParent().GetNodeOrNull<Node2D>("Table");

        GD.Print("[SERVER] Waiting for verified match session and game-server credential.");
    }

    public bool StartServer(int port)
    {
        if (_serverStarted) return true;
        if (RuntimeMode.IsServer && !ServerCredentialPolicy.IsValidGameServerKey(_gameServerKey))
        {
            GD.PrintErr("[SERVER] Missing or invalid game-server credential; refusing to bind ENet.");
            GetTree().Quit(1);
            return false;
        }
        if (port <= 0 || port > 65535)
        {
            GD.PrintErr($"[SERVER] Gecersiz port: {port}");
            return false;
        }

        var error = _peer.CreateServer(port, 10);
        if (error == Error.Ok)
        {
            _serverStarted = true;
            Multiplayer.MultiplayerPeer = _peer;
            GD.Print($"[SERVER] Port {port} hazir ve dinlemede.");
            Multiplayer.PeerConnected += OnPeerConnected;
            Multiplayer.PeerDisconnected += OnPeerDisconnected;

            // Kale Alanlarını Dinle
            if (_tableInstance != null)
            {
                var area2D = _tableInstance.GetNodeOrNull<Area2D>("Area2D");
                if (area2D != null)
                {
                    area2D.BodyEntered += OnCastleBodyEntered;
                }
            }
        }
        else
        {
            GD.PrintErr("[SERVER] Port acilamadi! Hata kodu: " + error);
        }

        return error == Error.Ok;
    }

    private void OnPeerConnected(long id)
    {
        if (!_playerIds.Contains(id)) _playerIds.Add(id);
        GD.Print($"[SERVER] Peer bağlandı, maç bileti bekleniyor: {id}");
    }

    private void OnPeerDisconnected(long id)
    {
        RemovePeerState(id);
        GD.Print($"[SERVER] Peer bağlantısı kapandı: {id}");
    }

    private void RemovePeerState(long peerId)
    {
        _authenticatedPlayers.Remove(peerId);
        _authenticatedUserIds.Remove(peerId);
        _pendingAuthentications.Remove(peerId);
        _hasShotThisTurn.Remove(peerId);
        _playerIds.Remove(peerId);
    }

    private void SendMatchSnapshot(long peerId)
    {
        var clientNodePeer = GetParent().GetNodeOrNull<Node>("Client");
        if (clientNodePeer == null) return;

        clientNodePeer.RpcId(peerId, "SyncTurn", _currentTurnPlayerId);
        clientNodePeer.RpcId(peerId, "SyncTurnTimer", _turnTimerActive ? Mathf.CeilToInt(_turnTimeRemaining) : -1);
        clientNodePeer.RpcId(peerId, "UpdateCastleHealth", "Radiant", _radiantHealth);
        clientNodePeer.RpcId(peerId, "UpdateCastleHealth", "Dire", _direHealth);

        foreach (Node node in GetTree().GetNodesInGroup("runes"))
        {
            if (node is Area2D rune)
            {
                int runeIndex = rune.HasMeta("rune_idx") ? (int)rune.GetMeta("rune_idx") : 0;
                clientNodePeer.RpcId(peerId, "SyncRune", rune.GlobalPosition, rune.Name, runeIndex);
            }
        }

        foreach (Node node in GetTree().GetNodesInGroup("balls"))
        {
            if (node is RigidBody2D ball)
            {
                int tIdx = ball.HasMeta("texture_idx") ? (int)ball.GetMeta("texture_idx") : 0;
                int team = ball.HasMeta("team_id") ? (int)ball.GetMeta("team_id") : 0;
                int hp = ball.HasMeta("health") ? (int)ball.GetMeta("health") : 20;
                int dmg = ball.HasMeta("damage") ? (int)ball.GetMeta("damage") : 0;
                string abilityJson = ball.HasMeta("ability_json") ? (string)ball.GetMeta("ability_json") : "{}";
                string ballName = ball.HasMeta("ball_name") ? (string)ball.GetMeta("ball_name") : string.Empty;
                string rarity = ball.HasMeta("ball_rarity") ? (string)ball.GetMeta("ball_rarity") : string.Empty;
                string description = ball.HasMeta("ball_description") ? (string)ball.GetMeta("ball_description") : string.Empty;
                clientNodePeer.RpcId(peerId, "SyncSpawnBall", ball.Name, ball.Position, tIdx, team, hp, dmg, abilityJson, ballName, rarity, description);
                int shield = ball.HasMeta("shield") ? (int)ball.GetMeta("shield") : 0;
                clientNodePeer.RpcId(peerId, "SyncBallStatsWithShield", ball.Name, hp, shield);
                if (ball.HasMeta("invulnerable") && (int)ball.GetMeta("invulnerable") != 0)
                    clientNodePeer.RpcId(peerId, "SyncInvulnerable", ball.Name);
            }
        }
    }

    // KRİTİK: Checksum hatasını önlemek ve rünleri senkronize etmek için gereken metotlar
    [Rpc(MultiplayerApi.RpcMode.Authority)]
    public void SyncRune(Vector2 pos, string name, int runeIdx) { }



    public void SpawnRuneAtPosition(Vector2 pos, int runeIdx)
    {
        var mainNode = GetParent<Main>();
        if (mainNode.runeScene == null) return;

        var rune = mainNode.runeScene.Instantiate<Area2D>();
        rune.GlobalPosition = pos;

        // Benzersiz bir isim veriyoruz
        string runeName = "Rune_" + Guid.NewGuid().ToString().Substring(0, 8);
        rune.Name = runeName;
        rune.AddToGroup("runes");

        // SUNUCUDA ÇARPIŞMAYI AKTİF ET
        rune.Monitoring = true;

        // KRİTİK: İsim "rune_idx" olarak belirlendi
        rune.SetMeta("rune_idx", runeIdx);

        AddChild(rune);

        // Sinyal bağlantısı
        rune.BodyEntered += (body) => OnRuneBodyEntered(body, rune);

        // O an oyunda olan herkese rünü bildir
                var clientNodeRune = GetParent().GetNodeOrNull<Node>("Client");
        if (clientNodeRune != null)
        {
            clientNodeRune.Rpc("SyncRune", pos, runeName, runeIdx);
        }
    }

    private void OnRuneBodyEntered(Node body, Area2D rune)
    {
        if (body is RigidBody2D ball && ball.IsInGroup("balls"))
        {
            // 1. Rünün üzerindeki meta veriyi al (0, 1, 2 vb.)
            int runeIdx = (int)rune.GetMeta("rune_idx", -1);
            var clientNodeRuneEffect = GetParent().GetNodeOrNull<Node>("Client");

        // 2. Senin oluşturduğun runeMap'e sor: "Bu sayı ne anlama geliyor?"
            if (runeMap.TryGetValue(runeIdx, out string runeTypeString))
            {
                // Rune türü health, lighting, trap, water, banana veya dice olabilir.
                GD.Print($"[SERVER] {ball.Name} rün aldı: {runeTypeString}");

                switch (runeTypeString)
                {
                    case "health":
                        // CAN VERME MANTIĞI (Eski kodundaki 0'ın yaptığı işi artık bu yapıyor)
                        var rng = new RandomNumberGenerator();
                        rng.Randomize();
                        int healAmount = rng.RandiRange(5, 10);
                        int newHealth = (int)ball.GetMeta("health", 0) + healAmount;
                        ball.SetMeta("health", newHealth);
                        clientNodeRuneEffect?.Rpc("SyncBallStats", ball.Name, newHealth);
                        break;

                    case "lighting":
                        GD.Print($"[SERVER] {ball.Name} yıldırım hızı kazandı!");
                        // Topun mevcut hızını anlık olarak 2 katına çıkar
                        ball.ApplyCentralImpulse(ball.LinearVelocity * 1.2f);
                        break;

                    case "trap":
                        GD.Print($"[SERVER] {ball.Name} tuzağa bastı! Hasar alıyor.");
                        int trapDamage = 5;
                        int healthAfterTrap = (int)ball.GetMeta("health", 0) - trapDamage;
                        ball.SetMeta("health", healthAfterTrap);
                        clientNodeRuneEffect?.Rpc("SyncBallStats", ball.Name, healthAfterTrap);

                        if (healthAfterTrap <= 0)
                        {
                            ball.QueueFree();
                            clientNodeRuneEffect?.Rpc("RemoveBall", ball.Name);
                        }
                        break;

                    case "dice":
                        int roll = new Random().Next(1, 7);
                        int currentDmg = ball.HasMeta("damage") ? (int)ball.GetMeta("damage") : 5;
                        int currentHp = ball.HasMeta("health") ? (int)ball.GetMeta("health") : 20;

                        GD.Print($"[DICE] {ball.Name} zar attı: {roll}");

                        if (roll <= 2)
                        {
                            int newHp = currentHp - 5;
                            ball.SetMeta("health", newHp);
                            GD.Print($"[DICE] ŞANSSIZ! {ball.Name} can kaybetti: {currentHp} → {newHp}");
                            clientNodeRuneEffect?.Rpc("SyncBallStats", ball.Name, newHp);
                            clientNodeRuneEffect?.Rpc("SyncDiceEffect", ball.Name, 1, 5); // Type 1 = HP Loss

                            if (newHp <= 0)
                            {
                                ball.QueueFree();
                                clientNodeRuneEffect?.Rpc("RemoveBall", ball.Name);
                                clientNodeRuneEffect?.Rpc("PlayBallExplosion", ball.Name);
                                CallDeferred(nameof(CheckWinCondition));
                            }
                        }
                        else if (roll >= 3 && roll <= 5)
                        {
                            int newDmg = currentDmg + 2;
                            ball.SetMeta("damage", newDmg);
                            GD.Print($"[DICE] ŞANSLI! {ball.Name} hasar kazandı: {currentDmg} → {newDmg}");
                            clientNodeRuneEffect?.Rpc("SyncBallDamage", ball.Name, newDmg);
                            clientNodeRuneEffect?.Rpc("SyncDiceEffect", ball.Name, 2, 2); // Type 2 = Damage Gain
                        }
                        else if (roll == 6)
                        {
                            int diceHealAmount = 20 - currentHp;
                            ball.SetMeta("health", 20);
                            GD.Print($"[DICE] JACKPOT! {ball.Name} dapat full HP iyileşme: {currentHp} → 20");
                            clientNodeRuneEffect?.Rpc("SyncBallStats", ball.Name, 20);
                            clientNodeRuneEffect?.Rpc("SyncDiceEffect", ball.Name, 3, diceHealAmount); // Type 3 = Jackpot
                        }
                        break;

                    case "water":
                        if (ball is PoolBall floatingBall && floatingBall.BallAbility is DefenseAbility { FloatOnWater: true })
                        {
                            GD.Print($"[WATER] {ball.Name} floats over the water effect.");
                            BroadcastAbilityVfx(floatingBall, string.Empty, "float_water");
                            break;
                        }
                        ball.LinearDamp = 3.0f;
                        GetTree().CreateTimer(2.0f).Timeout += () => {
                            if (IsInstanceValid(ball)) ball.LinearDamp = 0.1f;
                        };
                        break;

                    case "banana":
                        ball.LinearDamp = 0.0f;
                        GetTree().CreateTimer(4.0f).Timeout += () => {
                            if (IsInstanceValid(ball)) ball.LinearDamp = 0.1f;
                        };
                        break;
                }
            }
            ProcessRunePickup(rune);
        }
    }
    // Rünü hem sunucudan hem istemciden silen yardımcı fonksiyon
    private void ProcessRunePickup(Area2D rune)
    {
        string rName = rune.Name;

        // 1. Sunucudan sil
        rune.QueueFree();

        // 2. İstemcilere silme emri gönder
        var clientNodeRemoveRune = GetParent().GetNodeOrNull<Node>("Client");
        if (clientNodeRemoveRune != null)
        {
            clientNodeRemoveRune.Rpc("RemoveRune", rName);
        }
    }

    [Rpc(MultiplayerApi.RpcMode.Authority)]
    public void RequestSpawnBall(Vector2 pos, Vector2 force, int textureIndex, int teamId, int health, int damage, string abilityJson)
    {
        // GÜVENLİK: Sıra kontrolü (oyunun başından sonra spawn yok, ama güvenlik için kontrol edelim)
        long senderId = Multiplayer.GetRemoteSenderId();
        int senderTeam;
        if (senderId == 0)
        {
            senderTeam = teamId;
        }
        else if (!_authenticatedPlayers.TryGetValue(senderId, out senderTeam))
        {
            GD.PrintErr($"[SERVER] Yetkisiz spawn isteği! Peer {senderId} doğrulanmamış.");
            return;
        }

        teamId = senderTeam;
        GD.Print($"[SERVER] Top olusturuluyor: Pozisyon {pos}, Takim {teamId}");
        var main = GetParent<Main>();

        if (main.ballScene == null) return;

        GD.Print($"[SERVER] Top yaratma isteği alındı! Takım: {teamId}, Dokü: {textureIndex}, Pozisyon: {pos}");

        var match = GlobalData.Instance.ActiveMatch;
        if (match == null) return;

        // Takıma göre doğru deck'i bul
        DeckResponse deck = (teamId == 0) ? match.player1Deck : match.player2Deck;

        // textureIndex aslında ballTemplateId - 1 olarak geliyor
        BallItem item = deck.items.Find(i => i.ballTemplateId == textureIndex);

        if (item == null) return;

        int serverHealth = item.health;
        int serverDamage = item.attackPower;
        string abilityJsonString = string.IsNullOrWhiteSpace(abilityJson) ? "{}" : abilityJson;
        if (item.ability.ValueKind == JsonValueKind.Object)
            abilityJsonString = item.ability.GetRawText();

        var ball = (RigidBody2D)main.ballScene.Instantiate();
        ball.Name = "Ball_" + Guid.NewGuid().ToString().Substring(0, 8);

        // Loglarını koruyorum, ama gerçek değer serverHealth/serverDamage
        GD.Print($"[SERVER] Top sahnede oluşturuldu: {ball.Name} | HP: {serverHealth}");

        ball.SetMeta("team_id", teamId);
        ball.SetMeta("texture_idx", textureIndex);
        ball.SetMeta("ability_json", abilityJsonString);
        ball.SetMeta("ball_name", item.ballName ?? string.Empty);
        ball.SetMeta("ball_rarity", item.rarity ?? string.Empty);
        ball.SetMeta("ball_description", item.description ?? string.Empty);

        // Client’tan gelen health/damage yerine API’den gelen değerleri set ediyoruz
        ball.SetMeta("health", serverHealth);
        ball.SetMeta("max_health", serverHealth);
        ball.SetMeta("damage", serverDamage);

        if (ball is PoolBall poolBall)
        {
            poolBall.SetAbility(abilityJsonString);
            poolBall.TeamId = teamId;
            ball.SetMeta("stored_impact", 0f);
            if (poolBall.BallAbility is PhysicsAbility physicsStats)
            {
                if (physicsStats.WeightMultiplier > 0f) ball.Mass *= physicsStats.WeightMultiplier;
                if (physicsStats.GravityMultiplier > 0f) ball.GravityScale *= physicsStats.GravityMultiplier;
                if (physicsStats.SpeedMultiplier > 0f) force *= physicsStats.SpeedMultiplier;
            }

            // SPAWN SIRASINDAN DEFENSE ABILITY'NI UYGULA
            if (poolBall.BallAbility is DefenseAbility defenseAbility && !defenseAbility.ActivateOnStop)
            {
                if (defenseAbility.Invulnerable)
                {
                    if (defenseAbility.TryActivateInvulnerability(ball))
                        GD.Print($"[SPAWN] {ball.Name} invulnerable bayrağı set edildi.");
                }
                if (defenseAbility.Shield > 0)
                {
                    ball.SetMeta("shield", defenseAbility.Shield);
                    GD.Print($"[SPAWN] {ball.Name} shield set edildi: {defenseAbility.Shield}");
                }
                if (defenseAbility.Reflect > 0f)
                {
                    ball.SetMeta("reflect", defenseAbility.Reflect);
                    GD.Print($"[SPAWN] {ball.Name} reflect set edildi: {defenseAbility.Reflect}");
                }
            }
        }

        ball.ContactMonitor = true;
        ball.MaxContactsReported = 5;

        // Çarpışma sinyalini merkezi metoda bağlıyoruz
        ball.BodyEntered += (body) => OnBallCollision(ball, body);

        if (_tableInstance != null)
        {
            _tableInstance.AddChild(ball);
            ball.GlobalPosition = pos;
            ball.AddToGroup("balls");

            if (force != Vector2.Zero)
            {
                // Force clamp
                float MaxAllowedForce = 2000f;
                if (force.Length() > MaxAllowedForce)
                    force = force.Normalized() * MaxAllowedForce;

                ball.ApplyCentralImpulse(force);
            }

            var clientNode = GetParent().GetNode("Client");
            // Client’e de serverHealth/serverDamage ve yetenek JSON'u gönderiyoruz
            clientNode.Rpc("SyncSpawnBall", ball.Name, pos, textureIndex, teamId, serverHealth, serverDamage, abilityJsonString, item.ballName ?? string.Empty, item.rarity ?? string.Empty, item.description ?? string.Empty);

            if (ball is PoolBall spawnedPoolBall)
            {
                int vfxSeed = unchecked((int)GD.Randi());
                if (spawnedPoolBall.BallAbility is DefenseAbility spawnDef && !spawnDef.ActivateOnStop &&
                    (spawnDef.Shield > 0 || (spawnDef.Invulnerable && ball.HasMeta("invulnerable") && (int)ball.GetMeta("invulnerable") > 0)))
                {
                    clientNode.Rpc("PlayAbilityVfx", ball.Name, string.Empty, textureIndex, "defense_spawn", pos, 0f, vfxSeed);
                }
                else if (spawnedPoolBall.BallAbility is PhysicsAbility spawnPhy && spawnPhy.SpeedMultiplier > 1f && force != Vector2.Zero)
                {
                    clientNode.Rpc("PlayAbilityVfx", ball.Name, string.Empty, textureIndex, "wind_slash", pos, 0f, vfxSeed);
                }
                else if (spawnedPoolBall.BallAbility is PhysicsAbility heavyPhy && (heavyPhy.WeightMultiplier > 1f || heavyPhy.GravityMultiplier > 1f))
                {
                    clientNode.Rpc("PlayAbilityVfx", ball.Name, string.Empty, textureIndex, "heavy_spawn", pos, 0f, vfxSeed);
                }
            }
            GD.Print($"[BALL-SPAWN] Match={match.matchId} Server=godot_headless-{match.matchId} Ball={ball.Name} Team={teamId} Template={textureIndex} Position=({pos.X:F2},{pos.Y:F2}) UDP={match.serverPort}");
            ReportBallSpawnedEvent(match.matchId, match.serverPort, ball.Name, teamId, textureIndex, pos.X, pos.Y);
        }
    }

    private void ReportBallSpawnedEvent(string matchId, int serverPort, string ballId, int teamId,
            int ballTemplateId, float positionX, float positionY, int attempt = 0)
    {
        if (!RuntimeMode.IsServer || string.IsNullOrWhiteSpace(_gameServerKey)) return;

        var request = new HttpRequest();
        AddChild(request);
        var payload = JsonSerializer.Serialize(new
        {
            matchId,
            eventType = "BALL_SPAWNED",
            serverPort,
            ballId,
            teamId,
            ballTemplateId,
            positionX,
            positionY
        });
        string[] headers = { "Content-Type: application/json", "X-Game-Server-Key: " + _gameServerKey };
        request.RequestCompleted += (result, responseCode, responseHeaders, body) =>
        {
            request.QueueFree();
            if (result == (long)HttpRequest.Result.Success && responseCode >= 200 && responseCode < 300)
            {
                GD.Print($"[BALL-SPAWN] Konum event'i Kafka'ya gönderildi: {ballId} ({positionX:F2},{positionY:F2}), UDP={serverPort}");
                return;
            }

            GD.PrintErr($"[BALL-SPAWN] Event gönderilemedi. HTTP={responseCode}, result={result}, ball={ballId}");
            if (attempt < 3 && IsInsideTree())
            {
                GetTree().CreateTimer(2.0).Timeout += () =>
                {
                    if (IsInsideTree()) ReportBallSpawnedEvent(matchId, serverPort, ballId, teamId, ballTemplateId, positionX, positionY, attempt + 1);
                };
            }
        };

        Error error = BackendApiTransport.Request(request, "api/match/server-event",
                headers, HttpClient.Method.Post, payload);
        if (error != Error.Ok)
        {
            request.QueueFree();
            GD.PrintErr($"[BALL-SPAWN] API isteği başlatılamadı: {error}, ball={ballId}");
            if (attempt < 3 && IsInsideTree())
            {
                GetTree().CreateTimer(2.0).Timeout += () =>
                {
                    if (IsInsideTree()) ReportBallSpawnedEvent(matchId, serverPort, ballId, teamId, ballTemplateId, positionX, positionY, attempt + 1);
                };
            }
        }
    }


    // --- HASAR ALMAYI ENGELLEYEN MANTIK ---
    private void OnBallCollision(Node bodyA, Node bodyB)
    {
        if (!Multiplayer.IsServer()) return;
        if (!(bodyA is RigidBody2D ballA) || !(bodyB is RigidBody2D ballB)) return;

        // 1. Kendi topuna vurduysa veya çarpan top vuruş yapılan top değilse dur
        if (ballA.Name != _currentAttackerBallName) return;

        if (ballA is PoolBall attacker && ballB is PoolBall defender)
        {
            // Doğrudan çarpılan savunmacı top da durduğunda çalışan yeteneğini kurabilir.
            defender.ArmStopAbility();

            // YETENEKLİ VURUŞ: Bu turda henüz bu top tarafından yetenek kullanılmadıysa
            if (!_abilityUsedThisTurn.Contains(attacker.Name))
            {
                if (attacker.BallAbility is DamageAbility mudSlowAbility &&
                    string.Equals(mudSlowAbility.Effect, "mud_slow", StringComparison.OrdinalIgnoreCase))
                {
                    int attackerTeamForSlow = (int)attacker.GetMeta("team_id");
                    int defenderTeamForSlow = (int)defender.GetMeta("team_id");
                    float slowPercent = Mathf.Clamp(mudSlowAbility.SlowPercent, 0f, 0.9f);
                    int slowShots = Math.Clamp(mudSlowAbility.SlowShots, 0, 10);
                    if (attackerTeamForSlow != defenderTeamForSlow && slowPercent > 0f && slowShots > 0)
                    {
                        defender.SetMeta("mud_slow_percent", slowPercent);
                        defender.SetMeta("mud_slow_shots_remaining", slowShots);
                        AbilityLogger.Log(attacker, "MudSlow", "APPLIED",
                            $"Target: {defender.Name}; next {slowShots} launch(es) reduced by {slowPercent:P0}");
                        _abilityUsedThisTurn.Add(attacker.Name);

                        int mudTemplateId = attacker.HasMeta("texture_idx") ? (int)attacker.GetMeta("texture_idx") : 0;
                        GetParent().GetNodeOrNull<Node>("Client")?.Rpc(
                            "PlayAbilityVfx",
                            attacker.Name,
                            defender.Name,
                            mudTemplateId,
                            "mud_slow",
                            defender.GlobalPosition,
                            0f,
                            unchecked((int)GD.Randi()));
                    }
                }
                else if (attacker.BallAbility is DamageAbility pierceAbility &&
                    !pierceAbility.ActivateOnStop && pierceAbility.Pierce)
                {
                    // Pierce, ekstra hasar üretmez; aşağıdaki normal çarpışma hasarı
                    // kalkanı atlayarak doğrudan cana uygulanır.
                    AbilityLogger.Log(attacker, "DamageAbility", "TRIGGERED",
                        "Effect: normal collision damage will bypass shield");
                    _abilityUsedThisTurn.Add(attacker.Name);

                    var clientNodeAbility = GetParent().GetNodeOrNull<Node>("Client");
                    clientNodeAbility?.Rpc("SyncAbilityActivated", attacker.Name, "damage",
                        (int)attacker.GetMeta("damage"));
                    int pierceTemplateId = attacker.HasMeta("texture_idx") ? (int)attacker.GetMeta("texture_idx") : 0;
                    clientNodeAbility?.Rpc(
                        "PlayAbilityVfx",
                        attacker.Name,
                        defender.Name,
                        pierceTemplateId,
                        "light_beam",
                        attacker.GlobalPosition,
                        0f,
                        unchecked((int)GD.Randi()));
                }
                else if (attacker.BallAbility is DamageAbility damageAbility && !damageAbility.ActivateOnStop)
                {
                    AbilityLogger.Log(attacker, "DamageAbility", "TRIGGERED",
                        $"AOE Radius: {damageAbility.AreaOfEffect}, Damage: {damageAbility.Value}");
                    var targetsInAOE = GetBallsInArea(attacker.GlobalPosition, damageAbility.AreaOfEffect);
                    if (!targetsInAOE.Contains(defender))
                        targetsInAOE.Add(defender);
                    int affectedEnemyCount = 0;
                    foreach (var target in targetsInAOE)
                    {
                        if (target == attacker) continue;
                        int targetTeam = (int)target.GetMeta("team_id");
                        int attackerTeam = (int)attacker.GetMeta("team_id");
                        if (targetTeam == attackerTeam) continue;

                        affectedEnemyCount++;
                        damageAbility.Execute(attacker, target);
                    }
                    AbilityLogger.Log(attacker, "DamageAbility", "EXECUTED",
                        $"Enemy targets found: {affectedEnemyCount}");
                    _abilityUsedThisTurn.Add(attacker.Name);

                    var clientNodeAbility = GetParent().GetNodeOrNull<Node>("Client");
                    clientNodeAbility?.Rpc("SyncAbilityActivated", attacker.Name, "damage", damageAbility.Value);

                    // Visual-only meteor shower is driven by the same JSON AOE radius.
                    // Gameplay damage above remains authoritative and server-side.
                    if (string.Equals(damageAbility.Effect, "meteor_shower", StringComparison.OrdinalIgnoreCase)
                        && damageAbility.AreaOfEffect > 0)
                    {
                        int meteorSeed = unchecked((int)GD.Randi());
                        clientNodeAbility?.Rpc(
                            "PlayMeteorShower",
                            attacker.GlobalPosition,
                            (float)damageAbility.AreaOfEffect,
                            meteorSeed);

                        GD.Print($"[METEOR] VFX broadcast | Ball={attacker.Name} | AOE={damageAbility.AreaOfEffect} | Seed={meteorSeed}");
                    }
                    else
                    {
                        int dmgTemplateId = attacker.HasMeta("texture_idx") ? (int)attacker.GetMeta("texture_idx") : 0;
                        clientNodeAbility?.Rpc(
                            "PlayAbilityVfx",
                            attacker.Name,
                            defender.Name,
                            dmgTemplateId,
                            damageAbility.Effect,
                            attacker.GlobalPosition,
                            (float)damageAbility.AreaOfEffect,
                            unchecked((int)GD.Randi()));
                    }
                }
                else if (attacker.BallAbility is PhysicsAbility physicsAbility && !physicsAbility.ActivateOnStop)
                {
                    AbilityLogger.Log(attacker, "PhysicsAbility", "TRIGGERED",
                        $"Target: {defender.Name}, Push: {physicsAbility.Push}");
                    attacker.BallAbility?.Execute(attacker, defender);
                    AbilityLogger.Log(attacker, "PhysicsAbility", "EXECUTE_RETURNED",
                        $"Target: {defender.Name}");
                    _abilityUsedThisTurn.Add(attacker.Name);

                    var clientNodeAbility = GetParent().GetNodeOrNull<Node>("Client");
                    clientNodeAbility?.Rpc("SyncAbilityActivated", attacker.Name, "physics", 0);
                    int phyTemplateId = attacker.HasMeta("texture_idx") ? (int)attacker.GetMeta("texture_idx") : 0;
                    float phyRadius = physicsAbility.PullRadius > 0f ? physicsAbility.PullRadius : physicsAbility.AreaOfEffect;
                    clientNodeAbility?.Rpc(
                        "PlayAbilityVfx",
                        attacker.Name,
                        defender.Name,
                        phyTemplateId,
                        "physics",
                        attacker.GlobalPosition,
                        phyRadius,
                        unchecked((int)GD.Randi()));
                }
            }
        }

        if (ballB.IsQueuedForDeletion() || (ballB.HasMeta("health") && (int)ballB.GetMeta("health") <= 0)) return;

        // 2. Takım Kontrolü (Dost Ateşi Kapalı)
        int teamA = (int)ballA.GetMeta("team_id");
        int teamB = (int)ballB.GetMeta("team_id");
        if (teamA == teamB) return;

        if (_comboTargetsHitThisShot.Add(ballB.Name))
        {
            _comboCount++;
            if (_comboCount >= 2)
                GetParent().GetNodeOrNull<Node>("Client")?.Rpc("SyncCombo", _comboCount);
        }

        // Cotton Wad cushions the physical knockback from normal contact.
        if (ballB is PoolBall cottonBall && cottonBall.BallAbility is DefenseAbility { SoftImpact: true })
        {
            ballB.LinearVelocity *= 0.5f;
            ballB.AngularVelocity *= 0.5f;
            BroadcastAbilityVfx(cottonBall, ballA.Name, "soft_impact");
        }

        if (ballB is PoolBall anchoredBall &&
            ((anchoredBall.BallAbility is DefenseAbility { Sturdy: true }) ||
             (anchoredBall.BallAbility is PhysicsAbility anchoredPhy && anchoredPhy.PushResist > 0f)))
        {
            BroadcastAbilityVfx(anchoredBall, ballA.Name, "knockback_resist");
        }

        // 3. Hasar Uygulama
        int damageValue = (int)ballA.GetMeta("damage");
        int targetHealth = (int)ballB.GetMeta("health");
        if (ballB is PoolBall impactReceiver && impactReceiver.BallAbility is PhysicsAbility { StoreImpact: true })
        {
            float stored = ballB.HasMeta("stored_impact") ? (float)ballB.GetMeta("stored_impact") : 0f;
            ballB.SetMeta("stored_impact", stored + ballA.LinearVelocity.Length());
            BroadcastAbilityVfx(impactReceiver, ballA.Name, "store_impact");
        }

        // Invulnerable kontrolü (Tek seferlik koruma - ilk darbeyi emer)
        if (ballB.HasMeta("invulnerable") && (int)ballB.GetMeta("invulnerable") > 0)
        {
            ballB.SetMeta("invulnerable", 0);
            GD.Print($"[HIT] {ballA.Name} vurdu -> {ballB.Name} invulnerable, hasar alınmadı. Koruma harcanmış.");
            var clientNodeInvul = GetParent().GetNodeOrNull<Node>("Client");
            clientNodeInvul?.Rpc("SyncInvulnerable", ballB.Name);
            return;
        }

        if (ballB is PoolBall defensiveBall && defensiveBall.BallAbility is DefenseAbility defensiveAbility)
        {
            int adjusted = defensiveAbility.ModifyIncomingDamage(damageValue);
            if (adjusted < damageValue)
                BroadcastAbilityVfx(defensiveBall, ballA.Name, "defense_block");
            if (adjusted == 0)
            {
                GD.Print($"[DEFENSE] {ballB.Name} blocked or thresholded the hit.");
                return;
            }
            damageValue = adjusted;
        }

        if (ballB.HasMeta("bounce_override") && (int)ballB.GetMeta("bounce_override") == 1)
        {
            damageValue = (int)Math.Ceiling(damageValue * 0.5f);
            ballB.SetMeta("bounce_override", 0);
            GD.Print($"[HIT] {ballA.Name} vurdu -> {ballB.Name} soft impact sayesinde hasar yarılandı: {damageValue}");
        }
        // Light Beam gibi Pierce yeteneği normal vuruş hasarını kalkanın üzerinden geçirir.
        // Invulnerable kontrolü yukarıda kaldığı için bu koruma hâlâ hasarı engeller.
        bool piercesShield = ballA is PoolBall piercingBall &&
            piercingBall.BallAbility is DamageAbility piercingDamageAbility &&
            piercingDamageAbility.Pierce && !piercingDamageAbility.ActivateOnStop ||
            (ballA is PoolBall counterAttacker && ballB is PoolBall counterDefender && CounterRules.HasEffect(counterAttacker, counterDefender, "ignore_shield"));

        // Shield kontrolü (Pierce aktifken atlanır)
        if (!piercesShield && ballB.HasMeta("shield") && (int)ballB.GetMeta("shield") > 0)
        {
            int shield = (int)ballB.GetMeta("shield");
            if (shield >= damageValue)
            {
                ballB.SetMeta("shield", shield - damageValue);
                int newShield = shield - damageValue;
                GD.Print($"[HIT] {ballA.Name} vurdu -> {ballB.Name} shield absorbe etti. Kalan shield: {newShield}");
                var clientNodeShield = GetParent().GetNodeOrNull<Node>("Client");
                clientNodeShield?.Rpc("SyncShieldUpdated", ballB.Name, damageValue, newShield);
                return;
            }
            else
            {
                damageValue -= shield;
                ballB.SetMeta("shield", 0);
                GD.Print($"[HIT] {ballA.Name} vurdu -> {ballB.Name} shield kırıldı, kalan hasar: {damageValue}");
                var clientNodeShieldBreak = GetParent().GetNodeOrNull<Node>("Client");
                clientNodeShieldBreak?.Rpc("SyncShieldUpdated", ballB.Name, shield, 0);
            }
        }

        targetHealth -= damageValue;
        ballB.SetMeta("health", targetHealth);

        // Normal collision damage also triggers SQL-defined lifesteal.
        if (ballA is PoolBall lifestealAttacker && lifestealAttacker.BallAbility is DamageAbility lifestealAbility && lifestealAbility.Lifesteal > 0)
        {
            int attackerHealth = (int)ballA.GetMeta("health");
            int attackerMaxHealth = ballA.HasMeta("max_health") ? (int)ballA.GetMeta("max_health") : attackerHealth + lifestealAbility.Lifesteal;
            int healedHealth = Math.Min(attackerMaxHealth, attackerHealth + lifestealAbility.Lifesteal);
            ballA.SetMeta("health", healedHealth);
            int attackerShield = ballA.HasMeta("shield") ? (int)ballA.GetMeta("shield") : 0;
            GetParent().GetNodeOrNull<Node>("Client")?.Rpc("SyncBallStatsWithShield", ballA.Name, healedHealth, attackerShield);
        }

        if (piercesShield && ballA is PoolBall piercingAttacker)
        {
            int remainingShield = ballB.HasMeta("shield") ? (int)ballB.GetMeta("shield") : 0;
            AbilityLogger.Log(piercingAttacker, "DamageAbility", "APPLIED",
                $"Target: {ballB.Name}, HP Damage: {damageValue}, New HP: {targetHealth}, Shield bypassed, Remaining Shield: {remainingShield}");
        }

        // Reflect
        if (ballB is PoolBall reflector && reflector.BallAbility is DefenseAbility defenseAbility && defenseAbility.Reflect > 0f)
        {
            int reflectedDamage = (int)Math.Ceiling(damageValue * defenseAbility.Reflect);
            int attackerHealth = (int)ballA.GetMeta("health");
            ballA.SetMeta("health", attackerHealth - reflectedDamage);
            AbilityLogger.Log(reflector, "ReflectAbility", "APPLIED",
                $"Target: {ballA.Name}, Damage: {reflectedDamage}, Target HP: {attackerHealth - reflectedDamage}");
            GD.Print($"[REFLECT] {ballB.Name} reflected {reflectedDamage} damage back to {ballA.Name}.");
            BroadcastAbilityVfx(reflector, ballA.Name, "reflect");

            var clientNodeReflect = GetParent().GetNodeOrNull<Node>("Client");
            if (clientNodeReflect != null)
            {
                int attackerShield = ballA.HasMeta("shield") ? (int)ballA.GetMeta("shield") : 0;
                clientNodeReflect.Rpc("SyncBallStatsWithShield", ballA.Name, attackerHealth - reflectedDamage, attackerShield);
                if (attackerHealth - reflectedDamage <= 0)
                {
                    ballA.QueueFree();
                    clientNodeReflect.Rpc("RemoveBall", ballA.Name);
                    clientNodeReflect.Rpc("PlayBallExplosion", ballA.Name);
                    CallDeferred(nameof(CheckWinCondition));
                }
            }
        }

        int currentShield = ballB.HasMeta("shield") ? (int)ballB.GetMeta("shield") : 0;
        var clientNodeDamage = GetParent().GetNode("Client");
        clientNodeDamage.Rpc("SyncBallStatsWithShield", ballB.Name, targetHealth, currentShield);

        GD.Print($"[HIT] {ballA.Name} vurdu -> {ballB.Name} hasar aldi. Yeni Can: {targetHealth}");

        if (targetHealth <= 0)
        {
            ballB.QueueFree();
            clientNodeDamage.Rpc("RemoveBall", ballB.Name);
            clientNodeDamage.Rpc("PlayBallExplosion", ballB.Name);

            CallDeferred(nameof(CheckWinCondition));
        }
    }

    private void OnCastleBodyEntered(Node body)
    {
        if (!Multiplayer.IsServer()) return;
        if (body is RigidBody2D ball)
        {
            if (_castleHitCooldown.Contains(ball.Name)) return;

            int ballTeam = (int)ball.GetMeta("team_id");
            int damageValue = ball.HasMeta("damage") ? (int)ball.GetMeta("damage") : 10;

            // Radiant Kalesi Kontrolü (Sol taraf - Genelde Team 0 Radiant, Team 1 Dire kabul edilir)
            if (ball.GlobalPosition.X < 300)
            {
                // Eğer giren top Dire'ın (Team 1) topuysa Radiant hasar alır
                if (ballTeam == 1)
                {
                    _radiantHealth -= damageValue;
                    GD.Print($"[CASTLE HIT] Radiant hasar aldi! Yeni Can: {_radiantHealth}");
                    UpdateCastleOnClients("Radiant", _radiantHealth);
                }
            }
            // Dire Kalesi Kontrolü (Sağ taraf)
            else if (ball.GlobalPosition.X > 900)
            {
                // Eğer giren top Radiant'ın (Team 0) topuysa Dire hasar alır
                if (ballTeam == 0)
                {
                    _direHealth -= damageValue;
                    GD.Print($"[CASTLE HIT] Dire hasar aldi! Yeni Can: {_direHealth}");
                    UpdateCastleOnClients("Dire", _direHealth);
                }
            }

            _castleHitCooldown.Add(ball.Name);
            GetTree().CreateTimer(0.5f).Timeout += () => _castleHitCooldown.Remove(ball.Name);
        }
    }

    private List<PoolBall> GetBallsInArea(Vector2 position, int radius)
    {
        var ballsInArea = new List<PoolBall>();
        var ballsGroup = GetTree().GetNodesInGroup("balls");
        foreach (var ball in ballsGroup)
        {
            if (ball is PoolBall poolBall)
            {
                float distance = poolBall.GlobalPosition.DistanceTo(position);
                if (distance <= radius)
                {
                    ballsInArea.Add(poolBall);
                }
            }
        }
        return ballsInArea;
    }

    private void OnTurnEnd()
    {
    }

    private void UpdateCastleOnClients(string side, int health)
    {
        var clientNodeCastle = GetParent().GetNodeOrNull<Node>("Client");
        if (clientNodeCastle != null)
        {
            clientNodeCastle.Rpc("UpdateCastleHealth", side, health);

            // Can 0 veya altına düştü mü?
            if (health <= 0 && !_isGameOver)
            {
                int winnerTeam = (side == "Radiant") ? 1 : 0;
                FinishMatch(winnerTeam, "castle_destroyed");
            }
        }
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer)]
    public void RequestHitBall(string ballName, Vector2 force)
    {
        if (!Multiplayer.IsServer()) return;

        long senderId = Multiplayer.GetRemoteSenderId();

        // GÜVENLİK 1: Oyuncu doğrulandı mı?
        if (!_authenticatedPlayers.TryGetValue(senderId, out int senderIndex))
        {
            GD.PrintErr($"[SERVER] Yetkisiz vuruş denemesi! Peer: {senderId}");
            return;
        }

        // GÜVENLİK 2: Sıra kontrolü
        if (senderIndex != _currentTurnPlayerId)
        {
            GD.Print($"[SERVER] Sıra dışı vuruş! Sıra: {_currentTurnPlayerId}, Gönderen: {senderIndex}");
            return;
        }

        // Süre dolması veya topların durmasını bekleme aşamasında hamle kabul etme.
        if (!_turnTimerActive)
            return;

        // GÜVENLİK 3: Tüm toplar tamamen mi durdu? (Rapid-Fire engellemesi)
        if (AnyBallMoving())
        {
            GD.Print($"[SERVER] Toplar hâlâ hareket ediyor. Yeni vuruş engellendi.");
            return;
        }
    

        // GÜVENLİK 4: Bu turda zaten vurdu mu? (Per-turn shot limiti)
        if (_hasShotThisTurn.ContainsKey(senderId) && _hasShotThisTurn[senderId])
        {
            GD.PrintErr($"[SERVER] Oyuncu {senderId} bu turda zaten vurmuş! Tekrar vuramaz.");
            return;
        }

        // GÜVENLİK 5: Force clamp
        float maxAllowedForce = 1200f;
        if (force.Length() > maxAllowedForce)
        {
            force = force.Normalized() * maxAllowedForce;
            GD.Print($"[SERVER] {ballName} için aşırı güç algılandı, limitlendi.");
        }

        var ball = _tableInstance.GetNodeOrNull<RigidBody2D>(ballName);
        if (ball != null)
        {
            // Top sahipliğini kontrol et
            if (!IsBallOwnedByTeam(ball, senderIndex))
            {
                GD.Print($"[SERVER] Oyuncu {senderIndex} bu topa vuramaz: {ballName}");
                return;
            }

            // Vuran topu "Aktif Saldırgan" olarak işaretle
            _currentAttackerBallName = ball.Name;
            _comboTargetsHitThisShot.Clear();
            _comboCount = 0;
            _abilityUsedThisTurn.Clear();

            if (ball is PoolBall launchedBall)
                launchedBall.ArmStopAbility();

            if (ball.HasMeta("mud_slow_percent"))
            {
                float slowPercent = Mathf.Clamp((float)ball.GetMeta("mud_slow_percent"), 0f, 0.9f);
                int remainingShots = ball.HasMeta("mud_slow_shots_remaining")
                    ? (int)ball.GetMeta("mud_slow_shots_remaining")
                    : 1;
                if (remainingShots > 0)
                {
                    force *= 1f - slowPercent;
                    remainingShots--;
                    if (remainingShots > 0)
                        ball.SetMeta("mud_slow_shots_remaining", remainingShots);
                    else
                    {
                        ball.RemoveMeta("mud_slow_percent");
                        ball.RemoveMeta("mud_slow_shots_remaining");
                    }
                    GD.Print($"[SPECIAL] MudSlow | CONSUMED | Ball: {ball.Name} | Launch force reduced by {slowPercent:P0}; slowed launches remaining: {remainingShots}");
                }
                else
                {
                    ball.RemoveMeta("mud_slow_percent");
                    ball.RemoveMeta("mud_slow_shots_remaining");
                }
            }

            ball.Sleeping = false;
            ball.ApplyCentralImpulse(force);

            // Bu turda bu oyuncu vurdu olarak işaretle (Rapid-Fire engelleme)
            _hasShotThisTurn[senderId] = true;

            // Sıra karşı tarafa geçer; sayaç toplar durunca başlar.
            ChangeTurn();
            _turnTimerActive = false;
            _turnTimeRemaining = TURN_DURATION_SECONDS;
            BroadcastTurnTimer(-1);
        }
    }

    private bool IsBallOwnedByTeam(Node ball, int teamId)
    {
        if (!ball.HasMeta("team_id"))
            return false;

        return (int)ball.GetMeta("team_id") == teamId;
    }

 
private bool AnyBallMoving()
{
    const float linearSpeedThreshold = 1.0f;
    const float angularSpeedThreshold = 0.05f;

    foreach (Node n in GetTree().GetNodesInGroup("balls"))
    {
        if (n is not RigidBody2D rb)
            continue;

        // Uyuyan top hareket etmiyor kabul edilir.
        if (rb.Sleeping)
            continue;

        float linearSpeed = rb.LinearVelocity.Length();
        float angularSpeed = Mathf.Abs(rb.AngularVelocity);

        if (linearSpeed > linearSpeedThreshold ||
            angularSpeed > angularSpeedThreshold)
        {
           
            return true;
        }
    }

    return false;
}


    private void ChangeTurn()
    {
        _currentTurnPlayerId = (_currentTurnPlayerId == 0) ? 1 : 0;

        // Yeni tur: tüm oyuncuların vuruş hakkını sıfırla
        foreach (var key in _hasShotThisTurn.Keys)
        {
            _hasShotThisTurn[key] = false;
        }

        // Client düğümünü bul ve RPC gönder
        var clientNode = GetParent().GetNodeOrNull("Client");
        if (clientNode != null)
            clientNode.Rpc("SyncTurn", _currentTurnPlayerId);
    }

    private void TryStartTurnTimer()
    {
        if (!_matchHasStarted || _isGameOver || _turnTimerActive || AnyBallMoving())
            return;

        _turnTimeRemaining = TURN_DURATION_SECONDS;
        _turnTimerActive = true;
        GD.Print($"[TURN-TIMER] Team {_currentTurnPlayerId} için 45 saniye başladı.");
        BroadcastTurnTimer(45);
    }

    private void BroadcastTurnTimer(int secondsRemaining)
    {
        if (_lastTurnTimerBroadcast == secondsRemaining)
            return;

        _lastTurnTimerBroadcast = secondsRemaining;
        GetParent().GetNodeOrNull<Node>("Client")?.Rpc("SyncTurnTimer", secondsRemaining);
    }

    private void UpdateTurnTimer(double delta)
    {
        if (!_matchHasStarted || _isGameOver)
            return;

        if (!_turnTimerActive)
        {
            TryStartTurnTimer();
            return;
        }

        _turnTimeRemaining -= (float)delta;
        int secondsRemaining = Mathf.Max(0, Mathf.CeilToInt(_turnTimeRemaining));
        BroadcastTurnTimer(secondsRemaining);
        if (_turnTimeRemaining > 0f)
            return;

        GD.Print($"[TURN-TIMER] Team {_currentTurnPlayerId} süreyi kullandı; maç devam ediyor, sıra rakibe geçiyor.");
        _turnTimerActive = false;
        ChangeTurn();
        TryStartTurnTimer();
    }

    public override void _Process(double delta)
    {
        if (DisplayServer.GetName() != "headless") return;
        UpdateTurnTimer(delta);
        var clientNode = GetParent().GetNodeOrNull("Client");
        if (clientNode == null) return;

        // GÜVENLİK: Tick rate sınırlaması (20 Hz = 50ms) - Network Flooding engelleme
        _positionUpdateTimer += (float)delta;
        if (_positionUpdateTimer < POSITION_UPDATE_INTERVAL)
            return;

        _positionUpdateTimer = 0f;

        foreach (Node node in GetTree().GetNodesInGroup("balls"))
        {
            if (node is RigidBody2D ball && (!ball.Sleeping || ball.LinearVelocity.Length() > 0.1f))
            {
                clientNode.Rpc("UpdateBallPosition", ball.Name, ball.GlobalPosition, ball.Rotation);
            }
        }
    }

    // Server.cs içindeki CheckWinCondition metodunu şu şekilde revize et:
    private void BroadcastAbilityVfx(PoolBall source, string targetName, string effectKey, float radius = 0f)
    {
        var clientNode = GetParent().GetNodeOrNull<Node>("Client");
        if (clientNode == null)
            return;

        int templateId = source.HasMeta("texture_idx") ? (int)source.GetMeta("texture_idx") : 0;
        clientNode.Rpc(
            "PlayAbilityVfx",
            source.Name,
            targetName,
            templateId,
            effectKey,
            source.GlobalPosition,
            radius,
            unchecked((int)GD.Randi()));
    }

    internal void CheckWinCondition()
    {
        var allBalls = GetTree().GetNodesInGroup("balls");
        int radiantBalls = 0;
        int direBalls = 0;

        foreach (Node node in allBalls)
        {
            if (node is RigidBody2D ball && IsInstanceValid(ball) && !ball.IsQueuedForDeletion())
            {
                int team = ball.HasMeta("team_id") ? (int)ball.GetMeta("team_id") : -1;
                if (team == 0) radiantBalls++;
                else if (team == 1) direBalls++;
            }
        }

        GD.Print($"[SERVER] Kalan Toplar -> Radiant: {radiantBalls}, Dire: {direBalls}");
        if (_isGameOver) return;

        if (radiantBalls == 0)
        {
            GD.Print("[SERVER] Radiant topları bitti! Dire kazandı.");
            FinishMatch(1, "team_balls_eliminated");
        }
        else if (direBalls == 0)
        {
            GD.Print("[SERVER] Dire topları bitti! Radiant kazandı.");
            FinishMatch(0, "team_balls_eliminated");
        }
    }

    private void FinishMatch(int winnerTeamId, string reason)
    {
        if (_isGameOver) return;
        _isGameOver = true;
        _turnTimerActive = false;
        BroadcastTurnTimer(-1);
        GD.Print($"[SERVER] Maç bitti. Kazanan takım: {winnerTeamId}, neden: {reason}");
        GetParent().GetNodeOrNull<Node>("Client")?.Rpc("OnGameOver", winnerTeamId);
        ReportMatchResult(winnerTeamId);
    }

    private void ReportMatchResult(int winnerTeamId)
    {
        if (!RuntimeMode.IsServer || _resultReported || _resultReportInFlight) return;

        MatchSessionData match = GlobalData.Instance?.ActiveMatch;
        if (match == null || string.IsNullOrWhiteSpace(match.matchId) || string.IsNullOrWhiteSpace(_gameServerKey))
        {
            GD.PrintErr("[MATCH-RESULT] Maç kimliği veya server anahtarı yok; 5 saniye sonra yeniden denenecek.");
            ScheduleResultRetry(winnerTeamId);
            return;
        }

        string winnerId = winnerTeamId == 0 ? match.player1Id : match.player2Id;
        if (string.IsNullOrWhiteSpace(winnerId))
        {
            GD.PrintErr("[MATCH-RESULT] Kazanan oyuncu ID'si yok; 5 saniye sonra yeniden denenecek.");
            ScheduleResultRetry(winnerTeamId);
            return;
        }

        var request = new HttpRequest();
        AddChild(request);
        _resultReportInFlight = true;
        string payload = JsonSerializer.Serialize(new { sessionId = match.matchId, winnerId, draw = false });
        string[] headers = { "Content-Type: application/json", "X-Game-Server-Key: " + _gameServerKey };

        request.RequestCompleted += (result, responseCode, responseHeaders, body) =>
        {
            _resultReportInFlight = false;
            request.QueueFree();
            if (result == (long)HttpRequest.Result.Success && responseCode >= 200 && responseCode < 300)
            {
                _resultReported = true;
                GD.Print($"[MATCH-RESULT] Sonuç API'ye kaydedildi. HTTP {responseCode}, kazanan: {winnerId}");
                return;
            }

            string details = body == null ? "boş yanıt" : Encoding.UTF8.GetString(body);
            GD.PrintErr($"[MATCH-RESULT] Rapor başarısız. HTTP {responseCode}, result {result}: {details}");
            ScheduleResultRetry(winnerTeamId);
        };

        Error error = BackendApiTransport.Request(request, "api/matches/report",
                headers, HttpClient.Method.Post, payload);
        if (error != Error.Ok)
        {
            _resultReportInFlight = false;
            request.QueueFree();
            GD.PrintErr("[MATCH-RESULT] API isteği başlatılamadı: " + error);
            ScheduleResultRetry(winnerTeamId);
        }
    }

    private void ScheduleResultRetry(int winnerTeamId)
    {
        if (!IsInsideTree()) return;
        GetTree().CreateTimer(5.0).Timeout += () =>
        {
            if (IsInsideTree()) ReportMatchResult(winnerTeamId);
        };
    }
    public void SpawnBallAtPosition(Vector2 pos, int textureIdx, int teamId)
    {
        var rng = new RandomNumberGenerator();
        rng.Randomize();
        RequestSpawnBall(pos, Vector2.Zero, textureIdx, teamId, rng.RandiRange(15, 25), rng.RandiRange(5, 10), "{}");
    }
    [Rpc(MultiplayerApi.RpcMode.Authority)] public void OnGameOver(int winnerTeamId) { }

    [Rpc(MultiplayerApi.RpcMode.Authority)]
    public void SyncBallDamage(string ballName, int damage) { }
}

