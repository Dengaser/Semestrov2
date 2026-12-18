using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cluedo.Shared.Protocol;

/// <summary>Сериализация сообщений: одно сообщение = одна строка JSON.</summary>
public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize(GameMessage message) =>
        JsonSerializer.Serialize(message, Options);

    /// <summary>Разбирает строку JSON. При ошибке возвращает null (сервер не должен падать от мусора).</summary>
    public static GameMessage? TryParse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<GameMessage>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
