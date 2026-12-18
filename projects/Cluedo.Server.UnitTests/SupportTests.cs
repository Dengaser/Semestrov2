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
    [TestMethod]
    public void Cost_SameRoom_IsZero() =>
        Assert.AreEqual(0, Board.Cost("Холл", "Холл"));

    [TestMethod]
    public void Cost_NeighbourRooms_IsOne() =>
        Assert.AreEqual(1, Board.Cost("Холл", "Бильярдная"));

    [TestMethod]
    public void Cost_CenterToCorner_IsTwo() =>
        Assert.AreEqual(2, Board.Cost("Бильярдная", "Кухня"));

    [TestMethod]
    public void Cost_SecretPassage_IsOne()
    {
        Assert.AreEqual(1, Board.Cost("Кабинет", "Кухня"));
        Assert.AreEqual(1, Board.Cost("Оранжерея", "Гостиная"));
    }

    [TestMethod]
    public void Cost_FarRooms_IsThree() =>
        Assert.AreEqual(3, Board.Cost("Кабинет", "Бальный зал"));

    [TestMethod]
    public void CanReach_RespectsDice()
    {
        Assert.IsFalse(Board.CanReach("Холл", "Бальный зал", 1));
        Assert.IsTrue(Board.CanReach("Холл", "Бальный зал", 2));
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
