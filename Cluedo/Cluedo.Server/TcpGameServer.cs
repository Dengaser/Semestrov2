using System.Net;
using System.Net.Sockets;
using Cluedo.Server.Game;
using Cluedo.Shared.Protocol;

namespace Cluedo.Server;

/// <summary>TCP-сервер: принимает подключения и передаёт сообщения игровому движку.</summary>
public sealed class TcpGameServer
{
    private readonly TcpListener _listener;
    private readonly GameEngine _engine;
    private readonly object _sync = new();
    private readonly Dictionary<string, ClientHandler> _clients = new();

    public TcpGameServer(int port, int minPlayers)
    {
        _listener = new TcpListener(IPAddress.Any, port);
        _engine = new GameEngine(minPlayers);
        Port = port;
        MinPlayers = minPlayers;
    }

    public int Port { get; }
    public int MinPlayers { get; }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _listener.Start();
        Console.WriteLine($"Cluedo-сервер запущен на порту {Port}. Игроков для старта: {MinPlayers}. Ctrl+C — выход.");

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient tcp = await _listener.AcceptTcpClientAsync(cancellationToken);
                var handler = new ClientHandler(tcp, this);

                lock (_sync)
                {
                    _clients[handler.Id] = handler;
                }

                Console.WriteLine($"[{handler.Id[..4]}] подключился");
                _ = Task.Run(handler.RunAsync, CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
            // Штатная остановка.
        }
        finally
        {
            _listener.Stop();
            lock (_sync)
            {
                foreach (ClientHandler c in _clients.Values) c.Close();
            }
        }
    }

    internal void OnMessage(string clientId, GameMessage message)
    {
        // Игровое состояние меняется и очереди заполняются под одним замком —
        // так порядок сообщений у всех клиентов совпадает. Сама отправка идёт вне замка.
        lock (_sync)
        {
            Console.WriteLine($"[{clientId[..4]}] <- {message.Type}");
            Enqueue(_engine.Handle(clientId, message));
        }
    }

    internal void OnDisconnected(string clientId)
    {
        lock (_sync)
        {
            _clients.Remove(clientId);
            Console.WriteLine($"[{clientId[..4]}] отключился");
            Enqueue(_engine.Disconnect(clientId));
        }
    }

    private void Enqueue(IEnumerable<Outgoing> outgoing)
    {
        foreach (Outgoing item in outgoing)
        {
            if (_clients.TryGetValue(item.RecipientId, out ClientHandler? handler))
            {
                handler.Enqueue(item.Message);
            }
        }
    }
}
