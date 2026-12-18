using Cluedo.Shared.Models;

namespace Cluedo.Shared.Protocol;

/// <summary>
/// Единый конверт сообщения. Заполняются только поля, нужные для конкретного <see cref="Type"/>;
/// пустые поля (null) в JSON не передаются. Подробное описание — в README.md.
/// </summary>
public class GameMessage
{
    public MessageType Type { get; set; }

    // ----- Join -----
    public string? Nickname { get; set; }
    public string? Email { get; set; }

    // ----- Идентификаторы -----
    /// <summary>Кто выполнил действие / идентификатор игрока в Welcome / победитель в GameOver.</summary>
    public string? PlayerId { get; set; }

    /// <summary>Адресат события (например, кто делал предположение в CardShown).</summary>
    public string? TargetId { get; set; }

    // ----- Игровые сущности -----
    /// <summary>
    /// Положение на поле: название комнаты («Кухня») или клетка холла в виде «строка,столбец» («8,16»).
    /// Используется в MoveTo и PlayerMoved.
    /// </summary>
    public string? Position { get; set; }

    public string? Room { get; set; }
    public string? Suspect { get; set; }
    public string? Weapon { get; set; }
    public string? Card { get; set; }

    /// <summary>Сумма двух кубиков (DiceRolled, State).</summary>
    public int? Value { get; set; }

    /// <summary>Текст сообщения (Error, GameOver).</summary>
    public string? Text { get; set; }

    public bool? Correct { get; set; }

    // ----- Списки -----
    /// <summary>Карты на руках у игрока (GameStarted).</summary>
    public List<string>? Hand { get; set; }

    /// <summary>Карты, из которых игрок может выбрать для опровержения (DisproveRequest).</summary>
    public List<string>? Options { get; set; }

    // ----- Снимок состояния (State) -----
    public List<PlayerInfo>? Players { get; set; }
    /// <summary>Где стоит каждая фишка: название комнаты или клетка «строка,столбец».</summary>
    public Dictionary<string, string>? SuspectPositions { get; set; }
    public Dictionary<string, string>? WeaponRooms { get; set; }
    public GamePhase? Phase { get; set; }
    public string? CurrentPlayerId { get; set; }
    public string? HostId { get; set; }
    public bool? SuggestionUsed { get; set; }
    public int? MinPlayers { get; set; }
}
