namespace Cluedo.Shared.Game;

/// <summary>
/// Упрощённое поле: 9 комнат в сетке 3x3 (см. <see cref="CluedoData.Rooms"/>).
/// Стоимость перехода — манхэттенское расстояние между комнатами; тайные ходы
/// (Кабинет–Кухня, Гостиная–Оранжерея) стоят 1.
/// </summary>
public static class Board
{
    public const int Size = 3;

    private static readonly (string A, string B)[] SecretPassages =
    {
        ("Кабинет", "Кухня"),
        ("Гостиная", "Оранжерея")
    };

    public static (int Row, int Col) PositionOf(string room)
    {
        int index = Array.IndexOf(CluedoData.Rooms, room);
        if (index < 0)
        {
            throw new ArgumentException($"Неизвестная комната: {room}", nameof(room));
        }
        return (index / Size, index % Size);
    }

    public static string? SecretPassageFrom(string room)
    {
        foreach (var (a, b) in SecretPassages)
        {
            if (a == room) return b;
            if (b == room) return a;
        }
        return null;
    }

    public static int Cost(string from, string to)
    {
        if (from == to) return 0;
        if (SecretPassageFrom(from) == to) return 1;

        var (r1, c1) = PositionOf(from);
        var (r2, c2) = PositionOf(to);
        return Math.Abs(r1 - r2) + Math.Abs(c1 - c2);
    }

    public static bool CanReach(string from, string to, int dice) => Cost(from, to) <= dice;
}
