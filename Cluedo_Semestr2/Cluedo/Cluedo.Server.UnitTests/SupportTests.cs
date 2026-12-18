using System.Net;
using System.Net.Sockets;
using Cluedo.Shared.Game;
using Cluedo.Shared.Protocol;
using Cluedo.Shared.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Cluedo.Server.UnitTests;

[TestClass]
public class BoardTests
{
    private static int Steps(string from, string to, ISet<string>? blocked = null) =>
        Board.FindPath(from, to, blocked)?.Count ?? -1;

    [TestMethod]
    public void FindPath_SamePosition_IsEmpty() =>
        Assert.AreEqual(0, Steps("Кухня", "Кухня"));

    [TestMethod]
    public void FindPath_RoomToItsDoorCell_IsOneStep() =>
        Assert.AreEqual(1, Steps("Кухня", "8,16"));

    [TestMethod]
    public void FindPath_NeighbourRooms_AreCountedInSteps()
    {
        Assert.AreEqual(5, Steps("Кухня", "Кабинет"));
        Assert.AreEqual(4, Steps("Кухня", "Столовая"));
        Assert.AreEqual(4, Steps("Спальня", "Игровая"));
    }

    [TestMethod]
    public void FindPath_EndsWhenEnteringRoom()
    {
        IReadOnlyList<string> path = Board.FindPath("Кухня", "Кабинет")!;

        Assert.AreEqual("Кабинет", path[^1]);
        Assert.IsTrue(path.Take(path.Count - 1).All(step => !Board.IsRoom(step)),
            "Путь не должен проходить сквозь другие комнаты.");
    }

    [TestMethod]
    public void FindPath_DoorBlocked_ReturnsNull()
    {
        var blocked = new HashSet<string> { "8,16" };

        Assert.IsNull(Board.FindPath("Кухня", "Кабинет", blocked));
    }

    [TestMethod]
    public void FindPath_AvoidsBlockedCell()
    {
        string first = Board.FindPath("8,16", "8,13")![0];
        var blocked = new HashSet<string> { first };

        IReadOnlyList<string>? detour = Board.FindPath("8,16", "8,13", blocked);

        Assert.IsNotNull(detour);
        Assert.IsFalse(detour.Contains(first));
    }

    [TestMethod]
    public void AllRooms_AreReachableFromEachOther()
    {
        foreach (string a in CluedoData.Rooms)
        {
            foreach (string b in CluedoData.Rooms)
            {
                Assert.IsNotNull(Board.FindPath(a, b), $"{a} -> {b}");
            }
        }
    }

    [TestMethod]
    public void Doors_AreWalkableAndTouchTheirRoom()
    {
        foreach (RoomShape shape in Board.RoomShapes)
        {
            Assert.AreEqual(1, shape.Doors.Count, shape.Name);

            foreach (var (row, col) in shape.Doors)
            {
                Assert.IsTrue(Board.IsWalkable(row, col), $"{shape.Name}: дверь {row},{col} не на плитке");
                Assert.AreEqual(shape.Name, Board.DoorRoomAt(row, col));

                bool touches =
                    Board.RoomAt(row + 1, col) == shape.Name || Board.RoomAt(row - 1, col) == shape.Name ||
                    Board.RoomAt(row, col + 1) == shape.Name || Board.RoomAt(row, col - 1) == shape.Name;
                Assert.IsTrue(touches, $"{shape.Name}: дверь {row},{col} не примыкает к комнате");
            }
        }
    }

    [TestMethod]
    public void StartCells_AreDistinctWalkableAndNotDoors()
    {
        var cells = CluedoData.Suspects.Select(Board.StartCell).ToList();

        Assert.AreEqual(cells.Count, cells.Distinct().Count());
        foreach (var (row, col) in cells)
        {
            Assert.IsTrue(Board.IsWalkable(row, col));
            Assert.IsNull(Board.DoorRoomAt(row, col));
        }
    }

    [TestMethod]
    public void Reachable_RespectsStepLimit()
    {
        HashSet<string> none = Board.Reachable("Кухня", 0);
        HashSet<string> oneStep = Board.Reachable("Кухня", 1);

        CollectionAssert.AreEquivalent(new[] { "Кухня" }, none.ToList());
        CollectionAssert.AreEquivalent(new[] { "Кухня", "8,16" }, oneStep.ToList());
    }

    [TestMethod]
    public void Reachable_RoomsAreEndPoints()
    {
        // Из двери Кухни за 3 шага можно войти в Столовую (2 шага до её двери и вход),
        // но нельзя «пройти сквозь» Кухню в соседние комнаты.
        HashSet<string> reach = Board.Reachable("8,16", 3);

        Assert.IsTrue(reach.Contains("Столовая"));
        Assert.IsTrue(reach.Contains("Кухня"));
        Assert.IsFalse(reach.Contains("Кабинет"));
    }

    [TestMethod]
    public void SecretPassages_AreSymmetric()
    {
        Assert.AreEqual("Гостиная", Board.SecretPassageFrom("Спальня"));
        Assert.AreEqual("Спальня", Board.SecretPassageFrom("Гостиная"));
        Assert.AreEqual("Гараж", Board.SecretPassageFrom("Кухня"));
        Assert.IsNull(Board.SecretPassageFrom("Патио"));
    }

    [TestMethod]
    public void IsValidPosition_AcceptsRoomsAndHallCellsOnly()
    {
        Assert.IsTrue(Board.IsValidPosition("Кухня"));
        Assert.IsTrue(Board.IsValidPosition("8,16"));
        Assert.IsFalse(Board.IsValidPosition("0,0"));      // вне холла
        Assert.IsFalse(Board.IsValidPosition("12,12"));    // логотип в центре
        Assert.IsFalse(Board.IsValidPosition("Подвал"));
        Assert.IsFalse(Board.IsValidPosition("99,99"));
    }

    [TestMethod]
    public void Deck_HasTwentyOneUniqueCards()
    {
        Assert.AreEqual(21, CluedoData.AllCards.Length);
        Assert.AreEqual(21, CluedoData.AllCards.Distinct().Count());
    }
}

[TestClass]
public class ProtocolTests
{
    [TestMethod]
    public void Serialize_UsesEnumNamesAndSkipsNulls()
    {
        string json = ProtocolJson.Serialize(new GameMessage { Type = MessageType.Join, Nickname = "Alex" });

        StringAssert.Contains(json, "\"Type\":\"Join\"");
        StringAssert.Contains(json, "\"Nickname\":\"Alex\"");
        Assert.IsFalse(json.Contains("Email"));
    }

    [TestMethod]
    public void RoundTrip_PreservesFields()
    {
        var source = new GameMessage
        {
            Type = MessageType.Accuse,
            Suspect = "Мисс Скарлет",
            Weapon = "Нож",
            Room = "Кухня"
        };

        GameMessage? parsed = ProtocolJson.TryParse(ProtocolJson.Serialize(source));

        Assert.IsNotNull(parsed);
        Assert.AreEqual(MessageType.Accuse, parsed.Type);
        Assert.AreEqual("Мисс Скарлет", parsed.Suspect);
        Assert.AreEqual("Кухня", parsed.Room);
    }

    [TestMethod]
    public void TryParse_Garbage_ReturnsNull()
    {
        Assert.IsNull(ProtocolJson.TryParse("это не json"));
        Assert.IsNull(ProtocolJson.TryParse("{\"Type\":\"Bogus\"}"));
    }

    [TestMethod]
    public void TryParse_MissingType_GivesUnknown()
    {
        GameMessage? parsed = ProtocolJson.TryParse("{\"Nickname\":\"x\"}");

        Assert.IsNotNull(parsed);
        Assert.AreEqual(MessageType.Unknown, parsed.Type);
    }
}

[TestClass]
public class SecureChannelTests
{
    [TestMethod]
    public async Task Channel_EncryptedRoundTrip_WorksInBothDirections()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient tcp = await listener.AcceptTcpClientAsync();
            using SecureChannel channel = await SecureChannel.AcceptAsServerAsync(tcp.GetStream());
            string? received = await channel.ReceiveAsync();
            await channel.SendAsync("эхо: " + received);
        });

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using SecureChannel clientChannel = await SecureChannel.ConnectAsClientAsync(client.GetStream());

        await clientChannel.SendAsync("Привет, Cluedo!");
        string? reply = await clientChannel.ReceiveAsync();

        await serverTask;
        listener.Stop();

        Assert.AreEqual("эхо: Привет, Cluedo!", reply);
    }
}
