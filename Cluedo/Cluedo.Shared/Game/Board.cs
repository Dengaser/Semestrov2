namespace Cluedo.Shared.Game;

/// <summary>Прямоугольная комната на клеточной карте и её двери (клетки холла перед входом).</summary>
public sealed record RoomShape(string Name, int Row, int Col, int Height, int Width, IReadOnlyList<(int Row, int Col)> Doors);

/// <summary>
/// Клеточное поле 24x24. В центре — холл из плиток (по ним ходят фишки), вокруг — 9 комнат.
/// Положение фишки — строка: либо название комнаты, либо клетка «строка,столбец».
/// <para>Правила перемещения: шаг на соседнюю клетку по горизонтали или вертикали; вход в комнату возможен только
/// через дверь (клетку холла перед комнатой) и завершает движение; сквозь чужие фишки на клетках холла пройти нельзя;
/// выйти из комнаты можно только через её дверь. Тайные ходы (лестницы) соединяют Спальню с Гостиной
/// и Кухню с Гаражом и используются вместо броска кубиков.</para>
/// </summary>
public static class Board
{
    public const int Rows = 24;
    public const int Cols = 24;

    private static readonly RoomShape[] Shapes =
    {
        new("Спальня", 2, 1, 7, 7, new[] { (8, 8) }),
        new("Ванная", 1, 8, 4, 4, new[] { (5, 9) }),
        new("Кабинет", 2, 12, 5, 4, new[] { (7, 14) }),
        new("Кухня", 2, 17, 7, 6, new[] { (8, 16) }),
        new("Игровая", 9, 1, 7, 7, new[] { (10, 8) }),
        new("Столовая", 9, 17, 6, 6, new[] { (10, 16) }),
        new("Гараж", 16, 2, 7, 6, new[] { (17, 8) }),
        new("Патио", 19, 9, 4, 6, new[] { (18, 11) }),
        new("Гостиная", 15, 17, 8, 6, new[] { (15, 16) })
    };

    private static readonly (string A, string B)[] SecretPassages =
    {
        ("Спальня", "Гостиная"),
        ("Кухня", "Гараж")
    };

    /// <summary>Стартовые клетки в холле — по одной на каждого подозреваемого (в порядке CluedoData.Suspects).</summary>
    private static readonly (int Row, int Col)[] StartCells =
    {
        (6, 9), (9, 16), (17, 15), (15, 9), (6, 16), (12, 16)
    };

    private static readonly string?[,] RoomGrid = new string?[Rows, Cols];
    private static readonly bool[,] WalkableGrid = new bool[Rows, Cols];
    private static readonly Dictionary<(int Row, int Col), string> DoorRooms = new();

    static Board()
    {
        foreach (RoomShape shape in Shapes)
        {
            for (int r = shape.Row; r < shape.Row + shape.Height; r++)
            {
                for (int c = shape.Col; c < shape.Col + shape.Width; c++)
                {
                    RoomGrid[r, c] = shape.Name;
                }
            }

            foreach (var door in shape.Doors)
            {
                DoorRooms[door] = shape.Name;
            }
        }

        // Холл: прямоугольник строк 5..18 и столбцов 8..16 без комнат и без центрального блока с логотипом.
        for (int r = 5; r <= 18; r++)
        {
            for (int c = 8; c <= 16; c++)
            {
                bool centerLogo = r is >= 11 and <= 14 && c is >= 10 and <= 14;
                WalkableGrid[r, c] = RoomGrid[r, c] is null && !centerLogo;
            }
        }
    }

    public static IReadOnlyList<RoomShape> RoomShapes => Shapes;

    public static RoomShape ShapeOf(string room) =>
        Shapes.FirstOrDefault(s => s.Name == room)
        ?? throw new ArgumentException($"Неизвестная комната: {room}", nameof(room));

    private static bool InRange(int row, int col) => row >= 0 && row < Rows && col >= 0 && col < Cols;

    /// <summary>Комната, внутри которой лежит клетка (для отрисовки), либо null.</summary>
    public static string? RoomAt(int row, int col) => InRange(row, col) ? RoomGrid[row, col] : null;

    /// <summary>Можно ли встать на клетку холла.</summary>
    public static bool IsWalkable(int row, int col) => InRange(row, col) && WalkableGrid[row, col];

    /// <summary>Если клетка — дверь, возвращает комнату, в которую она ведёт.</summary>
    public static string? DoorRoomAt(int row, int col) =>
        DoorRooms.TryGetValue((row, col), out string? room) ? room : null;

    public static (int Row, int Col) StartCell(string suspect)
    {
        int index = Array.IndexOf(CluedoData.Suspects, suspect);
        if (index < 0)
        {
            throw new ArgumentException($"Неизвестный подозреваемый: {suspect}", nameof(suspect));
        }
        return StartCells[index];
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

    // ------------------------------------------------------------------
    // Положение: строка «комната» или «строка,столбец»
    // ------------------------------------------------------------------

    public static string Encode(int row, int col) => $"{row},{col}";

    public static bool IsRoom(string position) => Array.IndexOf(CluedoData.Rooms, position) >= 0;

    public static bool TryParseCell(string position, out int row, out int col)
    {
        row = col = 0;
        string[] parts = position.Split(',');
        return parts.Length == 2 &&
               int.TryParse(parts[0], out row) &&
               int.TryParse(parts[1], out col) &&
               InRange(row, col);
    }

    /// <summary>Допустимое положение: комната или клетка холла.</summary>
    public static bool IsValidPosition(string position) =>
        IsRoom(position) || (TryParseCell(position, out int r, out int c) && IsWalkable(r, c));

    // ------------------------------------------------------------------
    // Поиск пути
    // ------------------------------------------------------------------

    private static IEnumerable<string> Neighbors(string position, ISet<string> blocked)
    {
        if (IsRoom(position))
        {
            // Из комнаты выходим через её дверь (если на ней не стоит чужая фишка).
            foreach (var (row, col) in ShapeOf(position).Doors)
            {
                string door = Encode(row, col);
                if (!blocked.Contains(door)) yield return door;
            }
            yield break;
        }

        if (!TryParseCell(position, out int r, out int c))
        {
            yield break;
        }

        foreach (var (dr, dc) in new[] { (-1, 0), (1, 0), (0, -1), (0, 1) })
        {
            int nr = r + dr, nc = c + dc;
            string next = Encode(nr, nc);
            if (IsWalkable(nr, nc) && !blocked.Contains(next)) yield return next;
        }

        string? room = DoorRoomAt(r, c);
        if (room is not null) yield return room;
    }

    /// <summary>
    /// Кратчайший путь (без начальной позиции, с конечной). Пустой список, если позиции совпадают;
    /// null, если пути нет. Вход в комнату завершает движение. blockedCells — занятые клетки холла.
    /// </summary>
    public static IReadOnlyList<string>? FindPath(string from, string to, ISet<string>? blockedCells = null)
    {
        if (from == to) return Array.Empty<string>();

        ISet<string> blocked = blockedCells ?? new HashSet<string>();
        var parent = new Dictionary<string, string> { [from] = from };
        var queue = new Queue<string>();
        queue.Enqueue(from);

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            if (current == to) break;
            if (current != from && IsRoom(current)) continue; // вход в комнату завершает движение

            foreach (string next in Neighbors(current, blocked))
            {
                if (parent.ContainsKey(next)) continue;
                parent[next] = current;
                queue.Enqueue(next);
            }
        }

        if (!parent.ContainsKey(to)) return null;

        var path = new List<string>();
        for (string node = to; node != from; node = parent[node])
        {
            path.Add(node);
        }
        path.Reverse();
        return path;
    }

    /// <summary>Все положения (клетки и комнаты), до которых можно дойти не более чем за steps шагов, включая текущее.</summary>
    public static HashSet<string> Reachable(string from, int steps, ISet<string>? blockedCells = null)
    {
        ISet<string> blocked = blockedCells ?? new HashSet<string>();
        var distance = new Dictionary<string, int> { [from] = 0 };
        var queue = new Queue<string>();
        queue.Enqueue(from);

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            int d = distance[current];
            if (d >= steps) continue;
            if (current != from && IsRoom(current)) continue;

            foreach (string next in Neighbors(current, blocked))
            {
                if (distance.ContainsKey(next)) continue;
                distance[next] = d + 1;
                queue.Enqueue(next);
            }
        }

        return new HashSet<string>(distance.Keys);
    }
}
