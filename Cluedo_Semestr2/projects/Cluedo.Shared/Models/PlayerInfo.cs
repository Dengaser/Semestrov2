namespace Cluedo.Shared.Models;

/// <summary>Публичная информация об игроке (рассылается всем клиентам).</summary>
public class PlayerInfo
{
    public string Id { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;

    /// <summary>Персонаж (подозреваемый), которым играет игрок.</summary>
    public string Character { get; set; } = string.Empty;

    /// <summary>Цвет фишки в формате #RRGGBB.</summary>
    public string Color { get; set; } = "#888888";

    public bool IsConnected { get; set; } = true;

    /// <summary>Игрок выбыл (неверное обвинение или отключение), но его карты остаются в игре.</summary>
    public bool IsEliminated { get; set; }

    public int CardCount { get; set; }
}
