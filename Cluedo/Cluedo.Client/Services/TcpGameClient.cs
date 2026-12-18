using System.Net.Sockets;
using Cluedo.Shared.Protocol;
using Cluedo.Shared.Security;

namespace Cluedo.Client.Services;

/// <summary>
/// Сетевой клиент: подключение, шифрованный канал, отправка команд и приём событий.
/// Приём идёт в фоновой задаче, поэтому интерфейс не блокируется.
/// </summary>
public sealed class TcpGameClient : IDisposable
{
    private TcpClient? _tcp;
    private SecureChannel? _channel;
    private bool _disposed;

    /// <summary>Сообщение от сервера (вызывается из фонового потока).</summary>
    public event Action<GameMessage>? MessageReceived;

    /// <summary>Соединение потеряно не по инициативе пользователя.</summary>
    public event Action<string>? ConnectionLost;

    public bool IsConnected => _channel is not null && !_disposed;

    public async Task ConnectAsync(string host, int port)
    {
        if (_tcp is not null)
        {
            throw new InvalidOperationException("Клиент уже подключён.");
        }

        var tcp = new TcpClient();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                await tcp.ConnectAsync(host, port, cts.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("Сервер не отвечает. Проверьте адрес и порт.");
            }

            SecureChannel channel = await SecureChannel.ConnectAsClientAsync(tcp.GetStream());

            _tcp = tcp;
            _channel = channel;

            _ = Task.Run(() => ReceiveLoopAsync(channel));
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public Task SendAsync(GameMessage message)
    {
        if (_channel is null || _disposed)
        {
            throw new InvalidOperationException("Нет подключения к серверу.");
        }

        return _channel.SendAsync(ProtocolJson.Serialize(message));
    }

    // ----- Команды протокола (клиент -> сервер) -----

    public Task JoinAsync(string nickname, string email) =>
        SendAsync(new GameMessage { Type = MessageType.Join, Nickname = nickname, Email = email });

    public Task StartGameAsync() => SendAsync(new GameMessage { Type = MessageType.StartGame });

    public Task RollDiceAsync() => SendAsync(new GameMessage { Type = MessageType.RollDice });

    public Task MoveToAsync(string position) =>
        SendAsync(new GameMessage { Type = MessageType.MoveTo, Position = position });

    public Task SuggestAsync(string suspect, string weapon) =>
        SendAsync(new GameMessage { Type = MessageType.Suggest, Suspect = suspect, Weapon = weapon });

    public Task ShowCardAsync(string card) =>
        SendAsync(new GameMessage { Type = MessageType.ShowCard, Card = card });

    public Task AccuseAsync(string suspect, string weapon, string room) =>
        SendAsync(new GameMessage { Type = MessageType.Accuse, Suspect = suspect, Weapon = weapon, Room = room });

    public Task EndTurnAsync() => SendAsync(new GameMessage { Type = MessageType.EndTurn });

    private async Task ReceiveLoopAsync(SecureChannel channel)
    {
        try
        {
            while (true)
            {
                string? line = await channel.ReceiveAsync();
                if (line is null)
                {
                    if (!_disposed) ConnectionLost?.Invoke("Сервер закрыл соединение.");
                    break;
                }

                GameMessage? message = ProtocolJson.TryParse(line);
                if (message is not null)
                {
                    MessageReceived?.Invoke(message);
                }
            }
        }
        catch (Exception ex)
        {
            if (!_disposed) ConnectionLost?.Invoke($"Соединение прервано: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _channel?.Dispose();
        _tcp?.Dispose();
        _channel = null;
        _tcp = null;
    }
}
