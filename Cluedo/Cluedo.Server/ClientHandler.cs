using System.Net.Sockets;
using System.Threading.Channels;
using Cluedo.Shared.Protocol;
using Cluedo.Shared.Security;

namespace Cluedo.Server;

/// <summary>
/// Обслуживает одно TCP-подключение: рукопожатие, чтение сообщений клиента и
/// отдельную очередь исходящих сообщений (чтобы порядок доставки сохранялся,
/// а сетевой ввод-вывод не выполнялся под блокировкой игрового состояния).
/// </summary>
public sealed class ClientHandler
{
    private readonly TcpClient _tcp;
    private readonly TcpGameServer _server;
    private readonly Channel<GameMessage> _outbox =
        Channel.CreateUnbounded<GameMessage>(new UnboundedChannelOptions { SingleReader = true });

    public ClientHandler(TcpClient tcp, TcpGameServer server)
    {
        _tcp = tcp;
        _server = server;
    }

    public string Id { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Ставит сообщение в очередь отправки. Не блокирует вызывающий поток.</summary>
    public void Enqueue(GameMessage message) => _outbox.Writer.TryWrite(message);

    public async Task RunAsync()
    {
        SecureChannel? channel = null;
        Task? writerTask = null;

        try
        {
            channel = await SecureChannel.AcceptAsServerAsync(_tcp.GetStream());
            writerTask = WriteLoopAsync(channel);

            while (true)
            {
                string? line = await channel.ReceiveAsync();
                if (line is null) break;

                GameMessage? message = ProtocolJson.TryParse(line);
                if (message is null || message.Type == MessageType.Unknown)
                {
                    Enqueue(new GameMessage { Type = MessageType.Error, Text = "Некорректное сообщение." });
                    continue;
                }

                _server.OnMessage(Id, message);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[{Short}] соединение завершено: {ex.GetType().Name}");
        }
        finally
        {
            _outbox.Writer.TryComplete();
            _server.OnDisconnected(Id);

            if (writerTask is not null)
            {
                try { await writerTask; } catch { /* уже обработано в WriteLoopAsync */ }
            }

            channel?.Dispose();
            _tcp.Dispose();
        }
    }

    public void Close() => _tcp.Close();

    private string Short => Id[..4];

    private async Task WriteLoopAsync(SecureChannel channel)
    {
        try
        {
            await foreach (GameMessage message in _outbox.Reader.ReadAllAsync())
            {
                await channel.SendAsync(ProtocolJson.Serialize(message));
            }
        }
        catch (Exception)
        {
            // Клиент отключился: закрываем сокет, чтобы прервать чтение.
            _tcp.Close();
        }
    }
}
