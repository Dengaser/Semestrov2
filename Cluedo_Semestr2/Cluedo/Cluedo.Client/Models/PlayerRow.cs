using Microsoft.Maui.Graphics;

namespace Cluedo.Client.Models;

/// <summary>Строка списка игроков в правой панели.</summary>
public class PlayerRow
{
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public Color Color { get; set; } = Colors.Gray;
}

/// <summary>Строка блокнота детектива.</summary>
public class NotebookRow
{
    public string Card { get; set; } = string.Empty;
    public string Display { get; set; } = string.Empty;
    public bool Marked { get; set; }
}
