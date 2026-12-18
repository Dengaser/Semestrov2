using Cluedo.Server;

// Параметры: --port 8888 --players 4
int port = 8888;
int players = 4;

for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--port" && int.TryParse(args[i + 1], out int p)) port = p;
    if (args[i] == "--players" && int.TryParse(args[i + 1], out int n)) players = n;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var server = new TcpGameServer(port, players);
await server.RunAsync(cts.Token);
