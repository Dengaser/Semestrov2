namespace Cluedo.Shared.Models;

/// <summary>Фаза игры. Определяет, какие действия сейчас допустимы.</summary>
public enum GamePhase
{
    /// <summary>Ожидание игроков, игра ещё не начата.</summary>
    Lobby,
    /// <summary>Текущий игрок должен бросить кубик.</summary>
    Roll,
    /// <summary>Текущий игрок выбирает комнату (в пределах значения кубика).</summary>
    Move,
    /// <summary>Игрок в комнате: может сделать предположение, обвинение или завершить ход.</summary>
    Action,
    /// <summary>Ожидание, пока игрок выберет карту для опровержения предположения.</summary>
    Disprove,
    /// <summary>Игра завершена.</summary>
    GameOver
}
