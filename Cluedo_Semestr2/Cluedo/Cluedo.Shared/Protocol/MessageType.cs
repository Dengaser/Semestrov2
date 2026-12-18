namespace Cluedo.Shared.Protocol;

/// <summary>Типы сообщений собственного протокола Cluedo поверх TCP.</summary>
public enum MessageType
{
    /// <summary>Значение по умолчанию: поле Type отсутствует или не распознано.</summary>
    Unknown = 0,

    // ---------- Клиент -> Сервер ----------
    Join,
    StartGame,
    RollDice,
    MoveTo,
    Suggest,
    ShowCard,
    Accuse,
    EndTurn,

    // ---------- Сервер -> Клиент ----------
    Welcome,
    Error,
    State,
    GameStarted,
    DiceRolled,
    PlayerMoved,
    SuggestionMade,
    DisproveRequest,
    CardShown,
    AccusationResult,
    GameOver
}
