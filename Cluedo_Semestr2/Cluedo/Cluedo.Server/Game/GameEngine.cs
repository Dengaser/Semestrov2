using System.Text.RegularExpressions;
using Cluedo.Shared.Game;
using Cluedo.Shared.Models;
using Cluedo.Shared.Protocol;

namespace Cluedo.Server.Game;

/// <summary>Три карты в конверте: убийца, оружие, место.</summary>
public sealed record Solution(string Suspect, string Weapon, string Room);

/// <summary>Сообщение, которое нужно доставить конкретному клиенту.</summary>
public sealed class Outgoing
{
    public Outgoing(string recipientId, GameMessage message)
    {
        RecipientId = recipientId;
        Message = message;
    }

    public string RecipientId { get; }
    public GameMessage Message { get; }
}

/// <summary>
/// Правила и состояние игры. Не зависит от сети: принимает сообщения игроков и
/// возвращает список исходящих сообщений. Не потокобезопасен — вызывающий код
/// (TcpGameServer) обязан синхронизировать обращения.
/// </summary>
public sealed class GameEngine
{
    public const int MaxPlayers = 4;

    private static readonly Regex EmailRegex =
        new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

    private sealed class ServerPlayer
    {
        public string Id { get; set; } = string.Empty;
        public string Nickname { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Character { get; set; } = string.Empty;
        public string Color { get; set; } = string.Empty;
        public List<string> Hand { get; } = new();
        public bool IsConnected { get; set; } = true;
        public bool IsEliminated { get; set; }
    }

    private sealed record PendingSuggestion(string SuggesterId, string DisproverId, IReadOnlyList<string> Options);

    private readonly int _minPlayers;
    private readonly Random _rng;
    private readonly List<ServerPlayer> _players = new();
    private readonly Dictionary<string, string> _suspectPositions = new();
    private readonly Dictionary<string, string> _weaponRooms = new();

    private GamePhase _phase = GamePhase.Lobby;
    private int _currentIndex;
    private int _dice;
    private bool _suggestionUsed;
    private Solution? _solution;
    private PendingSuggestion? _pending;

    public GameEngine(int minPlayers = MaxPlayers, Random? rng = null)
    {
        _minPlayers = Math.Clamp(minPlayers, 2, MaxPlayers);
        _rng = rng ?? new Random();
    }

    // ------------------------------------------------------------------
    // Свойства для тестов и логирования
    // ------------------------------------------------------------------

    public GamePhase Phase => _phase;
    public Solution? Solution => _solution;
    public int PlayerCount => _players.Count;
    public string? HostId => _players.FirstOrDefault(p => p.IsConnected)?.Id;

    public string? CurrentPlayerId =>
        _phase is GamePhase.Lobby or GamePhase.GameOver || _players.Count == 0
            ? null
            : _players[_currentIndex].Id;

    public IReadOnlyList<string> GetHand(string playerId) =>
        Find(playerId)?.Hand.ToList() ?? new List<string>();

    public string? GetCharacter(string playerId) => Find(playerId)?.Character;

    /// <summary>Положение фишки игрока: название комнаты или клетка «строка,столбец».</summary>
    public string? GetPosition(string playerId)
    {
        ServerPlayer? p = Find(playerId);
        return p is not null && _suspectPositions.TryGetValue(p.Character, out string? position) ? position : null;
    }

    /// <summary>Комната, в которой стоит игрок, либо null, если он на клетке холла.</summary>
    public string? GetRoomOf(string playerId)
    {
        string? position = GetPosition(playerId);
        return position is not null && Board.IsRoom(position) ? position : null;
    }

    /// <summary>Ставит фишку игрока в заданное положение. Только для модульных тестов.</summary>
    internal void ForcePosition(string playerId, string position)
    {
        ServerPlayer p = Find(playerId) ?? throw new ArgumentException("Игрок не найден.", nameof(playerId));
        _suspectPositions[p.Character] = position;
    }

    public bool IsEliminated(string playerId) => Find(playerId)?.IsEliminated ?? false;

    // ------------------------------------------------------------------
    // Точки входа
    // ------------------------------------------------------------------

    public IReadOnlyList<Outgoing> Handle(string playerId, GameMessage message)
    {
        var o = new List<Outgoing>();

        if (message.Type == MessageType.Join)
        {
            Join(o, playerId, message);
            return o;
        }

        ServerPlayer? p = Find(playerId);
        if (p is null)
        {
            Error(o, playerId, "Сначала выполните вход (Join).");
            return o;
        }

        switch (message.Type)
        {
            case MessageType.StartGame: StartGame(o, p); break;
            case MessageType.RollDice: RollDice(o, p); break;
            case MessageType.MoveTo: MoveTo(o, p, message); break;
            case MessageType.Suggest: Suggest(o, p, message); break;
            case MessageType.ShowCard: ShowCard(o, p, message); break;
            case MessageType.Accuse: Accuse(o, p, message); break;
            case MessageType.EndTurn: EndTurn(o, p); break;
            default:
                Error(o, playerId, $"Недопустимый тип сообщения: {message.Type}.");
                break;
        }

        return o;
    }

    public IReadOnlyList<Outgoing> Disconnect(string playerId)
    {
        var o = new List<Outgoing>();
        ServerPlayer? p = Find(playerId);
        if (p is null)
        {
            return o;
        }

        // Вне партии игрока просто убираем из списка.
        if (_phase is GamePhase.Lobby or GamePhase.GameOver)
        {
            _players.Remove(p);

            // После конца партии в списке могут оставаться отключившиеся игроки —
            // сессия сбрасывается, когда не осталось ни одного подключённого.
            if (!_players.Any(x => x.IsConnected))
            {
                Reset();
            }
            else
            {
                Broadcast(o, BuildState());
            }
            return o;
        }

        // Во время партии игрок выбывает, но его карты остаются (сервер сам опровергает за него).
        bool wasCurrent = _players[_currentIndex] == p;
        p.IsConnected = false;
        p.IsEliminated = true;

        if (_pending is not null)
        {
            if (_pending.DisproverId == p.Id)
            {
                RevealCard(o, p, _pending.Options[0]);
            }
            else if (_pending.SuggesterId == p.Id)
            {
                _pending = null;
                _phase = GamePhase.Action;
            }
        }

        if (!_players.Any(x => x.IsConnected))
        {
            Reset();
            return o;
        }

        if (!EndGameIfDecided(o) && wasCurrent)
        {
            AdvanceTurn();
        }

        Broadcast(o, BuildState());
        return o;
    }

    // ------------------------------------------------------------------
    // Обработчики сообщений
    // ------------------------------------------------------------------

    private void Join(List<Outgoing> o, string id, GameMessage msg)
    {
        if (Find(id) is not null)
        {
            Error(o, id, "Вы уже вошли в игру.");
            return;
        }

        if (_phase is not (GamePhase.Lobby or GamePhase.GameOver))
        {
            Error(o, id, "Игра уже идёт. Дождитесь окончания партии.");
            return;
        }

        string nickname = (msg.Nickname ?? string.Empty).Trim();
        string email = (msg.Email ?? string.Empty).Trim();

        if (nickname.Length < 2 || nickname.Length > 20)
        {
            Error(o, id, "Никнейм должен содержать от 2 до 20 символов.");
            return;
        }

        if (email.Length > 64 || !EmailRegex.IsMatch(email))
        {
            Error(o, id, "Введите корректный адрес электронной почты.");
            return;
        }

        if (_players.Any(x => string.Equals(x.Nickname, nickname, StringComparison.OrdinalIgnoreCase)))
        {
            Error(o, id, "Этот никнейм уже занят.");
            return;
        }

        if (_players.Count >= MaxPlayers)
        {
            Error(o, id, $"Игра заполнена (максимум {MaxPlayers} игрока).");
            return;
        }

        string character = CluedoData.CharacterAssignmentOrder
            .First(c => _players.All(x => x.Character != c));

        _players.Add(new ServerPlayer
        {
            Id = id,
            Nickname = nickname,
            Email = email,
            Character = character,
            Color = CluedoData.CharacterColors[character]
        });

        To(o, id, new GameMessage { Type = MessageType.Welcome, PlayerId = id });
        Broadcast(o, BuildState());
    }

    private void StartGame(List<Outgoing> o, ServerPlayer p)
    {
        if (_phase is not (GamePhase.Lobby or GamePhase.GameOver))
        {
            Error(o, p.Id, "Игра уже идёт.");
            return;
        }

        if (HostId != p.Id)
        {
            Error(o, p.Id, "Начать игру может только хост (первый подключившийся игрок).");
            return;
        }

        _players.RemoveAll(x => !x.IsConnected);

        if (_players.Count < _minPlayers)
        {
            Error(o, p.Id, $"Для начала нужно игроков: {_minPlayers} (сейчас {_players.Count}).");
            Broadcast(o, BuildState());
            return;
        }

        // Конверт с решением.
        _solution = new Solution(
            Pick(CluedoData.Suspects),
            Pick(CluedoData.Weapons),
            Pick(CluedoData.Rooms));

        // Остальные карты раздаём по кругу.
        List<string> deck = Shuffled(CluedoData.AllCards.Where(c =>
            c != _solution.Suspect && c != _solution.Weapon && c != _solution.Room));

        foreach (ServerPlayer pl in _players)
        {
            pl.Hand.Clear();
            pl.IsEliminated = false;
        }

        for (int i = 0; i < deck.Count; i++)
        {
            _players[i % _players.Count].Hand.Add(deck[i]);
        }

        // Расстановка фишек и орудий по случайным комнатам.
        _suspectPositions.Clear();
        _weaponRooms.Clear();
        // Фишки игроков стоят на своих стартовых клетках холла, остальные подозреваемые — в случайных комнатах.
        foreach (string suspect in CluedoData.Suspects)
        {
            if (_players.Any(pl => pl.Character == suspect))
            {
                (int row, int col) = Board.StartCell(suspect);
                _suspectPositions[suspect] = Board.Encode(row, col);
            }
            else
            {
                _suspectPositions[suspect] = Pick(CluedoData.Rooms);
            }
        }

        foreach (string weapon in CluedoData.Weapons) _weaponRooms[weapon] = Pick(CluedoData.Rooms);

        _currentIndex = 0;
        _dice = 0;
        _suggestionUsed = false;
        _pending = null;
        _phase = GamePhase.Roll;

        foreach (ServerPlayer pl in _players)
        {
            To(o, pl.Id, new GameMessage
            {
                Type = MessageType.GameStarted,
                Hand = pl.Hand.OrderBy(c => Array.IndexOf(CluedoData.AllCards, c)).ToList()
            });
        }

        Broadcast(o, BuildState());
    }

    private void RollDice(List<Outgoing> o, ServerPlayer p)
    {
        if (!CheckTurn(o, p, GamePhase.Roll)) return;

        _dice = _rng.Next(1, 7) + _rng.Next(1, 7);
        _phase = GamePhase.Move;

        Broadcast(o, new GameMessage { Type = MessageType.DiceRolled, PlayerId = p.Id, Value = _dice });
        Broadcast(o, BuildState());
    }

    private void MoveTo(List<Outgoing> o, ServerPlayer p, GameMessage msg)
    {
        if (!CheckTurn(o, p, GamePhase.Roll, GamePhase.Move)) return;

        string? target = msg.Position;
        if (target is null || !Board.IsValidPosition(target))
        {
            Error(o, p.Id, "Неизвестная клетка или комната.");
            return;
        }

        string from = _suspectPositions[p.Character];

        if (_phase == GamePhase.Roll)
        {
            // До броска кубиков можно только воспользоваться тайным ходом.
            if (Board.SecretPassageFrom(from) != target)
            {
                Error(o, p.Id, "Сначала бросьте кубики (или воспользуйтесь тайным ходом из комнаты).");
                return;
            }
        }
        else if (target != from)
        {
            IReadOnlyList<string>? path = Board.FindPath(from, target, BlockedCellsFor(p));
            if (path is null)
            {
                Error(o, p.Id, "Туда не пройти: путь закрыт.");
                return;
            }

            if (path.Count > _dice)
            {
                Error(o, p.Id, $"Нужно шагов: {path.Count}, выпало: {_dice}.");
                return;
            }
        }

        _suspectPositions[p.Character] = target;
        _phase = GamePhase.Action;

        Broadcast(o, new GameMessage { Type = MessageType.PlayerMoved, PlayerId = p.Id, Position = target });
        Broadcast(o, BuildState());
    }

    /// <summary>Клетки холла, занятые фишками других (не выбывших) игроков: через них не пройти.</summary>
    private HashSet<string> BlockedCellsFor(ServerPlayer mover)
    {
        var blocked = new HashSet<string>();
        foreach (ServerPlayer other in _players)
        {
            if (other == mover || other.IsEliminated) continue;
            if (_suspectPositions.TryGetValue(other.Character, out string? position) && !Board.IsRoom(position))
            {
                blocked.Add(position);
            }
        }
        return blocked;
    }

    private void Suggest(List<Outgoing> o, ServerPlayer p, GameMessage msg)
    {
        if (!CheckTurn(o, p, GamePhase.Action)) return;

        if (_suggestionUsed)
        {
            Error(o, p.Id, "Предположение в этот ход уже сделано.");
            return;
        }

        string? suspect = msg.Suspect;
        string? weapon = msg.Weapon;
        if (suspect is null || !CluedoData.Suspects.Contains(suspect) ||
            weapon is null || !CluedoData.Weapons.Contains(weapon))
        {
            Error(o, p.Id, "Выберите подозреваемого и оружие.");
            return;
        }

        string? currentRoom = GetRoomOf(p.Id);
        if (currentRoom is null)
        {
            Error(o, p.Id, "Предположение можно сделать только внутри комнаты.");
            return;
        }

        string room = currentRoom;
        _suggestionUsed = true;

        // Подозреваемый и оружие «приглашаются» в комнату предположения.
        _suspectPositions[suspect] = room;
        _weaponRooms[weapon] = room;

        Broadcast(o, new GameMessage
        {
            Type = MessageType.SuggestionMade,
            PlayerId = p.Id,
            Suspect = suspect,
            Weapon = weapon,
            Room = room
        });

        // Ищем первого по часовой стрелке игрока, который может опровергнуть.
        for (int k = 1; k < _players.Count; k++)
        {
            ServerPlayer q = _players[(_currentIndex + k) % _players.Count];
            List<string> matching = q.Hand.Where(c => c == suspect || c == weapon || c == room).ToList();
            if (matching.Count == 0) continue;

            _pending = new PendingSuggestion(p.Id, q.Id, matching);

            if (matching.Count == 1 || !q.IsConnected)
            {
                RevealCard(o, q, matching[0]);
            }
            else
            {
                _phase = GamePhase.Disprove;
                To(o, q.Id, new GameMessage
                {
                    Type = MessageType.DisproveRequest,
                    PlayerId = p.Id,
                    Suspect = suspect,
                    Weapon = weapon,
                    Room = room,
                    Options = matching
                });
            }

            Broadcast(o, BuildState());
            return;
        }

        // Никто не смог опровергнуть.
        Broadcast(o, new GameMessage { Type = MessageType.CardShown, TargetId = p.Id });
        Broadcast(o, BuildState());
    }

    private void ShowCard(List<Outgoing> o, ServerPlayer p, GameMessage msg)
    {
        if (_phase != GamePhase.Disprove || _pending is null)
        {
            Error(o, p.Id, "Сейчас никого не нужно опровергать.");
            return;
        }

        if (_pending.DisproverId != p.Id)
        {
            Error(o, p.Id, "Сейчас карту показывает другой игрок.");
            return;
        }

        if (msg.Card is null || !_pending.Options.Contains(msg.Card))
        {
            Error(o, p.Id, "Этой картой нельзя опровергнуть предположение.");
            return;
        }

        RevealCard(o, p, msg.Card);
        Broadcast(o, BuildState());
    }

    private void Accuse(List<Outgoing> o, ServerPlayer p, GameMessage msg)
    {
        if (!CheckTurn(o, p, GamePhase.Roll, GamePhase.Move, GamePhase.Action)) return;

        string? suspect = msg.Suspect;
        string? weapon = msg.Weapon;
        string? room = msg.Room;
        if (suspect is null || !CluedoData.Suspects.Contains(suspect) ||
            weapon is null || !CluedoData.Weapons.Contains(weapon) ||
            room is null || !CluedoData.Rooms.Contains(room))
        {
            Error(o, p.Id, "Для обвинения выберите подозреваемого, оружие и комнату.");
            return;
        }

        bool correct = _solution is not null &&
                       suspect == _solution.Suspect &&
                       weapon == _solution.Weapon &&
                       room == _solution.Room;

        Broadcast(o, new GameMessage
        {
            Type = MessageType.AccusationResult,
            PlayerId = p.Id,
            Suspect = suspect,
            Weapon = weapon,
            Room = room,
            Correct = correct
        });

        if (correct)
        {
            _phase = GamePhase.GameOver;
            Broadcast(o, GameOverMessage(p, "Верное обвинение!"));
            Broadcast(o, BuildState());
            return;
        }

        p.IsEliminated = true;
        if (!EndGameIfDecided(o))
        {
            AdvanceTurn();
        }
        Broadcast(o, BuildState());
    }

    private void EndTurn(List<Outgoing> o, ServerPlayer p)
    {
        if (!CheckTurn(o, p, GamePhase.Action)) return;

        AdvanceTurn();
        Broadcast(o, BuildState());
    }

    // ------------------------------------------------------------------
    // Вспомогательные методы
    // ------------------------------------------------------------------

    private void RevealCard(List<Outgoing> o, ServerPlayer disprover, string card)
    {
        PendingSuggestion pending = _pending!;

        foreach (ServerPlayer q in _players.Where(x => x.IsConnected))
        {
            o.Add(new Outgoing(q.Id, new GameMessage
            {
                Type = MessageType.CardShown,
                PlayerId = disprover.Id,
                TargetId = pending.SuggesterId,
                // Саму карту видит только тот, кто делал предположение.
                Card = q.Id == pending.SuggesterId ? card : null
            }));
        }

        _pending = null;
        _phase = GamePhase.Action;
    }

    /// <summary>Завершает игру, если не осталось двух и более активных игроков.</summary>
    private bool EndGameIfDecided(List<Outgoing> o)
    {
        List<ServerPlayer> active = _players.Where(x => x.IsConnected && !x.IsEliminated).ToList();
        if (active.Count > 1)
        {
            return false;
        }

        _phase = GamePhase.GameOver;
        _pending = null;

        Broadcast(o, active.Count == 1
            ? GameOverMessage(active[0], "Остальные игроки выбыли.")
            : GameOverMessage(null, "Все игроки выбыли, дело осталось нераскрытым."));

        return true;
    }

    private GameMessage GameOverMessage(ServerPlayer? winner, string text) => new()
    {
        Type = MessageType.GameOver,
        PlayerId = winner?.Id,
        Nickname = winner?.Nickname,
        Suspect = _solution?.Suspect,
        Weapon = _solution?.Weapon,
        Room = _solution?.Room,
        Text = text
    };

    private void AdvanceTurn()
    {
        for (int k = 1; k <= _players.Count; k++)
        {
            int idx = (_currentIndex + k) % _players.Count;
            if (_players[idx].IsConnected && !_players[idx].IsEliminated)
            {
                _currentIndex = idx;
                break;
            }
        }

        _phase = GamePhase.Roll;
        _dice = 0;
        _suggestionUsed = false;
        _pending = null;
    }

    private bool CheckTurn(List<Outgoing> o, ServerPlayer p, params GamePhase[] allowed)
    {
        if (_phase is GamePhase.Lobby or GamePhase.GameOver)
        {
            Error(o, p.Id, "Игра ещё не началась.");
            return false;
        }

        if (_players[_currentIndex] != p)
        {
            Error(o, p.Id, "Сейчас не ваш ход.");
            return false;
        }

        if (!allowed.Contains(_phase))
        {
            Error(o, p.Id, "Это действие сейчас недоступно.");
            return false;
        }

        return true;
    }

    private void Reset()
    {
        _players.Clear();
        _suspectPositions.Clear();
        _weaponRooms.Clear();
        _phase = GamePhase.Lobby;
        _currentIndex = 0;
        _dice = 0;
        _suggestionUsed = false;
        _solution = null;
        _pending = null;
    }

    private GameMessage BuildState() => new()
    {
        Type = MessageType.State,
        Phase = _phase,
        Players = _players.Select(p => new PlayerInfo
        {
            Id = p.Id,
            Nickname = p.Nickname,
            Email = p.Email,
            Character = p.Character,
            Color = p.Color,
            IsConnected = p.IsConnected,
            IsEliminated = p.IsEliminated,
            CardCount = p.Hand.Count
        }).ToList(),
        CurrentPlayerId = CurrentPlayerId,
        HostId = HostId,
        Value = _dice,
        SuggestionUsed = _suggestionUsed,
        MinPlayers = _minPlayers,
        SuspectPositions = new Dictionary<string, string>(_suspectPositions),
        WeaponRooms = new Dictionary<string, string>(_weaponRooms)
    };

    private ServerPlayer? Find(string id) => _players.FirstOrDefault(p => p.Id == id);

    private string Pick(IReadOnlyList<string> list) => list[_rng.Next(list.Count)];

    private List<string> Shuffled(IEnumerable<string> source)
    {
        List<string> list = source.ToList();
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
        return list;
    }

    private void Broadcast(List<Outgoing> o, GameMessage message)
    {
        foreach (ServerPlayer p in _players.Where(x => x.IsConnected))
        {
            o.Add(new Outgoing(p.Id, message));
        }
    }

    private static void To(List<Outgoing> o, string id, GameMessage message) =>
        o.Add(new Outgoing(id, message));

    private static void Error(List<Outgoing> o, string id, string text) =>
        To(o, id, new GameMessage { Type = MessageType.Error, Text = text });
}
