namespace Cluedo.Shared.Game;

/// <summary>Карты и константы игры. Набор персонажей — издание 2016 года (вместо миссис Уайт — доктор Орхид).</summary>
public static class CluedoData
{
    public static readonly string[] Suspects =
    {
        "Мисс Скарлет", "Полковник Мастард", "Доктор Орхид",
        "Преподобный Грин", "Миссис Пикок", "Профессор Плам"
    };

    public static readonly string[] Weapons =
    {
        "Подсвечник", "Нож", "Свинцовая труба",
        "Револьвер", "Верёвка", "Гаечный ключ"
    };

    /// <summary>Порядок комнат = раскладка поля 3x3 построчно.</summary>
    public static readonly string[] Rooms =
    {
        "Кабинет", "Холл", "Гостиная",
        "Библиотека", "Бильярдная", "Столовая",
        "Оранжерея", "Бальный зал", "Кухня"
    };

    public static readonly string[] AllCards = Suspects.Concat(Weapons).Concat(Rooms).ToArray();

    /// <summary>В каком порядке игрокам выдаются персонажи (первые четыре — самые различимые по цвету).</summary>
    public static readonly string[] CharacterAssignmentOrder =
    {
        "Мисс Скарлет", "Миссис Пикок", "Преподобный Грин",
        "Полковник Мастард", "Доктор Орхид", "Профессор Плам"
    };

    public static readonly IReadOnlyDictionary<string, string> CharacterColors = new Dictionary<string, string>
    {
        ["Мисс Скарлет"] = "#E74C3C",
        ["Полковник Мастард"] = "#F39C12",
        ["Доктор Орхид"] = "#C2549D",
        ["Преподобный Грин"] = "#2ECC71",
        ["Миссис Пикок"] = "#3498DB",
        ["Профессор Плам"] = "#7D3C98"
    };

    public static string CategoryOf(string card)
    {
        if (Suspects.Contains(card)) return "подозреваемый";
        if (Weapons.Contains(card)) return "оружие";
        if (Rooms.Contains(card)) return "комната";
        return "?";
    }
}
