using Cluedo.Server.Game;
using Cluedo.Shared.Game;
using Cluedo.Shared.Models;
using Cluedo.Shared.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Cluedo.Server.UnitTests;

[TestClass]
public class GameEngineTests
{
    // ------------------------------------------------------------------
    // Вспомогательные методы
    // ------------------------------------------------------------------

    private sealed class Ctx
    {
        public Ctx(GameEngine engine, List<string> ids)
        {
            Engine = engine;
            Ids = ids;
        }

        public GameEngine Engine { get; }
        public List<string> Ids { get; }
        public string P(int i) => Ids[i];
    }

    private static IReadOnlyList<Outgoing> Send(Ctx c, string id, MessageType type, Action<GameMessage>? fill = null)
    {
        var message = new GameMessage { Type = type };
        fill?.Invoke(message);
        return c.Engine.Handle(id, message);
    }

    private static GameMessage? Find(IEnumerable<Outgoing> o, string recipient, MessageType type) =>
        o.Where(x => x.RecipientId == recipient && x.Message.Type == type)
         .Select(x => x.Message)
         .FirstOrDefault();

    private static Ctx Lobby(int players, int seed = 1, int minPlayers = 4)
    {
        var engine = new GameEngine(minPlayers, new Random(seed));
        var ctx = new Ctx(engine, new List<string>());

        for (int i = 0; i < players; i++)
        {
            string id = $"p{i}";
            ctx.Ids.Add(id);
            Send(ctx, id, MessageType.Join, m =>
            {
                m.Nickname = $"Игрок{i}";
                m.Email = $"p{i}@test.ru";
            });
        }

        return ctx;
    }

    private static Ctx Started(int players = 4, int seed = 1, int minPlayers = 4)
    {
        Ctx ctx = Lobby(players, seed, minPlayers);
        Send(ctx, ctx.P(0), MessageType.StartGame);
        return ctx;
    }

    private const string TestRoom = "Кухня";

    /// <summary>Игра началась, а фишка первого игрока стоит в комнате (чтобы сразу делать предположения).</summary>
    private static Ctx StartedInRoom(int players = 4, int seed = 1, int minPlayers = 4)
    {
        Ctx ctx = Started(players, seed, minPlayers);
        ctx.Engine.ForcePosition(ctx.P(0), TestRoom);
        return ctx;
    }

    private static Ctx FindScenario(Func<Ctx, bool> predicate)
    {
        for (int seed = 1; seed <= 3000; seed++)
        {
            Ctx ctx = StartedInRoom(4, seed);
            if (predicate(ctx)) return ctx;
        }

        Assert.Fail("Не найден подходящий сценарий раздачи карт.");
        return null!;
    }

    /// <summary>Первый игрок бросает кубик и остаётся в своей комнате.</summary>
    private static void RollAndStay(Ctx c)
    {
        Send(c, c.P(0), MessageType.RollDice);
        string room = c.Engine.GetRoomOf(c.P(0))!;
        Send(c, c.P(0), MessageType.MoveTo, m => m.Position = room);
    }

    private static bool IsSuspect(string card) => CluedoData.Suspects.Contains(card);
    private static bool IsWeapon(string card) => CluedoData.Weapons.Contains(card);

    // ------------------------------------------------------------------
    // Подключение
    // ------------------------------------------------------------------

    [TestMethod]
    public void Join_SendsWelcomeAndState()
    {
        var engine = new GameEngine(4, new Random(1));
        var ctx = new Ctx(engine, new List<string> { "a" });

        var o = Send(ctx, "a", MessageType.Join, m => { m.Nickname = "Alex"; m.Email = "alex@mail.ru"; });

        Assert.AreEqual("a", Find(o, "a", MessageType.Welcome)?.PlayerId);
        Assert.AreEqual(1, Find(o, "a", MessageType.State)?.Players?.Count);
    }

    [TestMethod]
    public void Join_FourPlayers_GetDifferentCharactersAndColors()
    {
        Ctx ctx = Lobby(4);
        var o = Send(ctx, ctx.P(0), MessageType.StartGame);   // любое сообщение, чтобы получить State
        var players = Find(o, ctx.P(0), MessageType.State)!.Players!;

        Assert.AreEqual(4, players.Count);
        Assert.AreEqual(4, players.Select(p => p.Character).Distinct().Count());
        Assert.AreEqual(4, players.Select(p => p.Color).Distinct().Count());
    }

    [TestMethod]
    public void Join_DuplicateNickname_ReturnsError()
    {
        Ctx ctx = Lobby(1);
        var o = Send(ctx, "other", MessageType.Join, m => { m.Nickname = "игрок0"; m.Email = "x@y.ru"; });

        Assert.IsNotNull(Find(o, "other", MessageType.Error));
        Assert.AreEqual(1, ctx.Engine.PlayerCount);
    }

    [TestMethod]
    public void Join_InvalidEmail_ReturnsError()
    {
        var engine = new GameEngine();
        var ctx = new Ctx(engine, new List<string>());

        var o = Send(ctx, "a", MessageType.Join, m => { m.Nickname = "Alex"; m.Email = "not-an-email"; });

        Assert.IsNotNull(Find(o, "a", MessageType.Error));
        Assert.AreEqual(0, engine.PlayerCount);
    }

    [TestMethod]
    public void Join_FifthPlayer_IsRejected()
    {
        Ctx ctx = Lobby(4);
        var o = Send(ctx, "p4", MessageType.Join, m => { m.Nickname = "Пятый"; m.Email = "p5@test.ru"; });

        Assert.IsNotNull(Find(o, "p4", MessageType.Error));
        Assert.AreEqual(4, ctx.Engine.PlayerCount);
    }

    [TestMethod]
    public void Join_DuringGame_IsRejected()
    {
        Ctx ctx = Started(3, minPlayers: 3);
        var o = Send(ctx, "late", MessageType.Join, m => { m.Nickname = "Опоздал"; m.Email = "l@test.ru"; });

        Assert.IsNotNull(Find(o, "late", MessageType.Error));
    }

    [TestMethod]
    public void Action_WithoutJoin_ReturnsError()
    {
        var engine = new GameEngine();
        var o = engine.Handle("ghost", new GameMessage { Type = MessageType.RollDice });

        Assert.AreEqual(MessageType.Error, o.Single().Message.Type);
    }

    // ------------------------------------------------------------------
    // Старт игры и раздача
    // ------------------------------------------------------------------

    [TestMethod]
    public void Start_NotHost_ReturnsError()
    {
        Ctx ctx = Lobby(4);
        var o = Send(ctx, ctx.P(1), MessageType.StartGame);

        Assert.IsNotNull(Find(o, ctx.P(1), MessageType.Error));
        Assert.AreEqual(GamePhase.Lobby, ctx.Engine.Phase);
    }

    [TestMethod]
    public void Start_NotEnoughPlayers_ReturnsError()
    {
        Ctx ctx = Lobby(3);
        var o = Send(ctx, ctx.P(0), MessageType.StartGame);

        Assert.IsNotNull(Find(o, ctx.P(0), MessageType.Error));
        Assert.AreEqual(GamePhase.Lobby, ctx.Engine.Phase);
    }

    [TestMethod]
    public void Start_DealsAllCardsExceptSolution()
    {
        Ctx ctx = Started();
        Solution solution = ctx.Engine.Solution!;

        List<string> all = ctx.Ids.SelectMany(id => ctx.Engine.GetHand(id)).ToList();

        Assert.AreEqual(18, all.Count);
        Assert.AreEqual(18, all.Distinct().Count());
        CollectionAssert.DoesNotContain(all, solution.Suspect);
        CollectionAssert.DoesNotContain(all, solution.Weapon);
        CollectionAssert.DoesNotContain(all, solution.Room);
        Assert.AreEqual(GamePhase.Roll, ctx.Engine.Phase);
        Assert.AreEqual(ctx.P(0), ctx.Engine.CurrentPlayerId);
    }

    [TestMethod]
    public void Start_EachPlayerReceivesOnlyOwnHand()
    {
        Ctx ctx = Lobby(4);
        var o = Send(ctx, ctx.P(0), MessageType.StartGame);

        foreach (string id in ctx.Ids)
        {
            var started = o.Where(x => x.RecipientId == id && x.Message.Type == MessageType.GameStarted).ToList();
            Assert.AreEqual(1, started.Count);
            CollectionAssert.AreEquivalent(ctx.Engine.GetHand(id).ToList(), started[0].Message.Hand);
        }
    }

    [TestMethod]
    public void Start_StateNeverContainsHandsOrSolution()
    {
        Ctx ctx = Lobby(4);
        var o = Send(ctx, ctx.P(0), MessageType.StartGame);

        GameMessage state = Find(o, ctx.P(0), MessageType.State)!;

        Assert.IsNull(state.Hand);
        Assert.IsNull(state.Card);
        Assert.IsNull(state.Suspect);
    }

    // ------------------------------------------------------------------
    // Ход: кубик, перемещение
    // ------------------------------------------------------------------

    [TestMethod]
    public void Roll_ProducesValueAndSwitchesToMove()
    {
        Ctx ctx = Started();
        var o = Send(ctx, ctx.P(0), MessageType.RollDice);

        GameMessage dice = Find(o, ctx.P(3), MessageType.DiceRolled)!;

        Assert.IsTrue(dice.Value is >= 2 and <= 12);
        Assert.AreEqual(ctx.P(0), dice.PlayerId);
        Assert.AreEqual(GamePhase.Move, ctx.Engine.Phase);
    }

    [TestMethod]
    public void Roll_NotYourTurn_ReturnsError()
    {
        Ctx ctx = Started();
        var o = Send(ctx, ctx.P(1), MessageType.RollDice);

        Assert.IsNotNull(Find(o, ctx.P(1), MessageType.Error));
        Assert.AreEqual(GamePhase.Roll, ctx.Engine.Phase);
    }

    [TestMethod]
    public void Start_PlayersBeginOnTheirStartCells()
    {
        Ctx ctx = Started();

        foreach (string id in ctx.Ids)
        {
            (int row, int col) = Board.StartCell(ctx.Engine.GetCharacter(id)!);
            Assert.AreEqual(Board.Encode(row, col), ctx.Engine.GetPosition(id));
            Assert.IsNull(ctx.Engine.GetRoomOf(id));
        }
    }

    [TestMethod]
    public void MoveTo_SameRoom_MovesToActionPhase()
    {
        Ctx ctx = StartedInRoom();
        Send(ctx, ctx.P(0), MessageType.RollDice);

        var o = Send(ctx, ctx.P(0), MessageType.MoveTo, m => m.Position = TestRoom);

        Assert.IsNotNull(Find(o, ctx.P(2), MessageType.PlayerMoved));
        Assert.AreEqual(GamePhase.Action, ctx.Engine.Phase);
    }

    [TestMethod]
    public void MoveTo_ReachableRoom_MovesThere()
    {
        // Из Кухни до Кабинета 5 шагов: ищем раздачу, где выпало достаточно.
        for (int seed = 1; seed <= 500; seed++)
        {
            Ctx ctx = StartedInRoom(4, seed);
            int dice = Send(ctx, ctx.P(0), MessageType.RollDice)
                .First(x => x.Message.Type == MessageType.DiceRolled).Message.Value!.Value;
            if (dice < 5) continue;

            var o = Send(ctx, ctx.P(0), MessageType.MoveTo, m => m.Position = "Кабинет");

            Assert.AreEqual("Кабинет", Find(o, ctx.P(1), MessageType.PlayerMoved)!.Position);
            Assert.AreEqual("Кабинет", ctx.Engine.GetRoomOf(ctx.P(0)));
            Assert.AreEqual(GamePhase.Action, ctx.Engine.Phase);
            return;
        }

        Assert.Fail("Не найден бросок, достаточный для перехода в Кабинет.");
    }

    [TestMethod]
    public void MoveTo_TooFar_ReturnsError()
    {
        for (int seed = 1; seed <= 500; seed++)
        {
            Ctx ctx = StartedInRoom(4, seed);
            int dice = Send(ctx, ctx.P(0), MessageType.RollDice)
                .First(x => x.Message.Type == MessageType.DiceRolled).Message.Value!.Value;
            if (dice >= 5) continue;

            var o = Send(ctx, ctx.P(0), MessageType.MoveTo, m => m.Position = "Кабинет");

            Assert.IsNotNull(Find(o, ctx.P(0), MessageType.Error));
            Assert.AreEqual(TestRoom, ctx.Engine.GetRoomOf(ctx.P(0)));
            Assert.AreEqual(GamePhase.Move, ctx.Engine.Phase);
            return;
        }

        Assert.Fail("Не найден слишком маленький бросок.");
    }

    [TestMethod]
    public void MoveTo_HallCell_PutsTokenOnTile()
    {
        Ctx ctx = StartedInRoom();
        Send(ctx, ctx.P(0), MessageType.RollDice);

        // (8,16) — дверь Кухни, от комнаты до неё один шаг.
        var o = Send(ctx, ctx.P(0), MessageType.MoveTo, m => m.Position = "8,16");

        Assert.AreEqual("8,16", Find(o, ctx.P(1), MessageType.PlayerMoved)!.Position);
        Assert.AreEqual("8,16", ctx.Engine.GetPosition(ctx.P(0)));
        Assert.IsNull(ctx.Engine.GetRoomOf(ctx.P(0)));
    }

    [TestMethod]
    public void MoveTo_UnknownOrNonWalkablePosition_ReturnsError()
    {
        Ctx ctx = StartedInRoom();
        Send(ctx, ctx.P(0), MessageType.RollDice);

        var unknown = Send(ctx, ctx.P(0), MessageType.MoveTo, m => m.Position = "Подвал");
        var wall = Send(ctx, ctx.P(0), MessageType.MoveTo, m => m.Position = "0,0");

        Assert.IsNotNull(Find(unknown, ctx.P(0), MessageType.Error));
        Assert.IsNotNull(Find(wall, ctx.P(0), MessageType.Error));
        Assert.AreEqual(GamePhase.Move, ctx.Engine.Phase);
    }

    [TestMethod]
    public void MoveTo_PathBlockedByOtherTokens_ReturnsError()
    {
        Ctx ctx = StartedInRoom();
        // Единственная дверь Кухни занята чужой фишкой.
        ctx.Engine.ForcePosition(ctx.P(1), "8,16");
        Send(ctx, ctx.P(0), MessageType.RollDice);

        var o = Send(ctx, ctx.P(0), MessageType.MoveTo, m => m.Position = "Кабинет");

        Assert.IsNotNull(Find(o, ctx.P(0), MessageType.Error));
        Assert.AreEqual(TestRoom, ctx.Engine.GetRoomOf(ctx.P(0)));
    }

    [TestMethod]
    public void MoveTo_SecretPassage_WorksBeforeRolling()
    {
        Ctx ctx = Started();
        ctx.Engine.ForcePosition(ctx.P(0), "Спальня");

        var o = Send(ctx, ctx.P(0), MessageType.MoveTo, m => m.Position = "Гостиная");

        Assert.AreEqual("Гостиная", Find(o, ctx.P(1), MessageType.PlayerMoved)!.Position);
        Assert.AreEqual("Гостиная", ctx.Engine.GetRoomOf(ctx.P(0)));
        Assert.AreEqual(GamePhase.Action, ctx.Engine.Phase);
    }

    [TestMethod]
    public void MoveTo_BeforeRolling_WithoutSecretPassage_ReturnsError()
    {
        Ctx ctx = StartedInRoom();

        var o = Send(ctx, ctx.P(0), MessageType.MoveTo, m => m.Position = "Кабинет");

        Assert.IsNotNull(Find(o, ctx.P(0), MessageType.Error));
        Assert.AreEqual(GamePhase.Roll, ctx.Engine.Phase);
    }

    [TestMethod]
    public void Suggest_OutsideRoom_ReturnsError()
    {
        Ctx ctx = StartedInRoom();
        Send(ctx, ctx.P(0), MessageType.RollDice);
        Send(ctx, ctx.P(0), MessageType.MoveTo, m => m.Position = "8,16");

        var o = Send(ctx, ctx.P(0), MessageType.Suggest, m => { m.Suspect = CluedoData.Suspects[0]; m.Weapon = CluedoData.Weapons[0]; });

        Assert.IsNotNull(Find(o, ctx.P(0), MessageType.Error));
        Assert.AreEqual(GamePhase.Action, ctx.Engine.Phase);
    }

    [TestMethod]
    public void EndTurn_PassesTurnToNextPlayer()
    {
        Ctx ctx = StartedInRoom();
        RollAndStay(ctx);

        Send(ctx, ctx.P(0), MessageType.EndTurn);

        Assert.AreEqual(ctx.P(1), ctx.Engine.CurrentPlayerId);
        Assert.AreEqual(GamePhase.Roll, ctx.Engine.Phase);
    }

    [TestMethod]
    public void EndTurn_BeforeMoving_ReturnsError()
    {
        Ctx ctx = Started();
        var o = Send(ctx, ctx.P(0), MessageType.EndTurn);

        Assert.IsNotNull(Find(o, ctx.P(0), MessageType.Error));
        Assert.AreEqual(ctx.P(0), ctx.Engine.CurrentPlayerId);
    }

    // ------------------------------------------------------------------
    // Предположения
    // ------------------------------------------------------------------

    [TestMethod]
    public void Suggest_MovesSuspectAndWeaponIntoRoom()
    {
        Ctx ctx = StartedInRoom();
        RollAndStay(ctx);
        string room = ctx.Engine.GetRoomOf(ctx.P(0))!;
        string suspect = CluedoData.Suspects[5];
        string weapon = CluedoData.Weapons[5];

        var o = Send(ctx, ctx.P(0), MessageType.Suggest, m => { m.Suspect = suspect; m.Weapon = weapon; });

        GameMessage made = Find(o, ctx.P(1), MessageType.SuggestionMade)!;
        GameMessage state = o.Last(x => x.RecipientId == ctx.P(1) && x.Message.Type == MessageType.State).Message;

        Assert.AreEqual(room, made.Room);
        Assert.AreEqual(room, state.SuspectPositions![suspect]);
        Assert.AreEqual(room, state.WeaponRooms![weapon]);
    }

    [TestMethod]
    public void Suggest_TwiceInOneTurn_ReturnsError()
    {
        Ctx ctx = StartedInRoom();
        RollAndStay(ctx);
        Send(ctx, ctx.P(0), MessageType.Suggest, m => { m.Suspect = CluedoData.Suspects[0]; m.Weapon = CluedoData.Weapons[0]; });

        var o = Send(ctx, ctx.P(0), MessageType.Suggest, m => { m.Suspect = CluedoData.Suspects[1]; m.Weapon = CluedoData.Weapons[1]; });

        Assert.IsNotNull(Find(o, ctx.P(0), MessageType.Error));
    }

    [TestMethod]
    public void Suggest_WithUnknownCards_ReturnsError()
    {
        Ctx ctx = StartedInRoom();
        RollAndStay(ctx);

        var o = Send(ctx, ctx.P(0), MessageType.Suggest, m => { m.Suspect = "Шерлок"; m.Weapon = CluedoData.Weapons[0]; });

        Assert.IsNotNull(Find(o, ctx.P(0), MessageType.Error));
    }

    [TestMethod]
    public void Suggest_SingleMatchingCard_IsShownOnlyToSuggester()
    {
        (string suspect, string weapon, string expected) plan = default;
        Ctx ctx = FindScenario(c =>
        {
            IReadOnlyList<string> hand = c.Engine.GetHand(c.P(1));
            string room = c.Engine.GetRoomOf(c.P(0))!;
            if (hand.Contains(room)) return false;

            string freeSuspect = CluedoData.Suspects.First(s => !hand.Contains(s));
            string freeWeapon = CluedoData.Weapons.First(w => !hand.Contains(w));
            string? handSuspect = hand.FirstOrDefault(IsSuspect);
            string? handWeapon = hand.FirstOrDefault(IsWeapon);

            if (handSuspect is not null) { plan = (handSuspect, freeWeapon, handSuspect); return true; }
            if (handWeapon is not null) { plan = (freeSuspect, handWeapon, handWeapon); return true; }
            return false;
        });

        RollAndStay(ctx);
        var o = Send(ctx, ctx.P(0), MessageType.Suggest, m => { m.Suspect = plan.suspect; m.Weapon = plan.weapon; });

        GameMessage toSuggester = Find(o, ctx.P(0), MessageType.CardShown)!;
        GameMessage toOther = Find(o, ctx.P(2), MessageType.CardShown)!;

        Assert.AreEqual(plan.expected, toSuggester.Card);
        Assert.AreEqual(ctx.P(1), toSuggester.PlayerId);
        Assert.IsNull(toOther.Card);
        Assert.AreEqual(ctx.P(1), toOther.PlayerId);
        Assert.AreEqual(GamePhase.Action, ctx.Engine.Phase);
    }

    [TestMethod]
    public void Suggest_MultipleMatchingCards_AsksDisproverToChoose()
    {
        (string suspect, string weapon) plan = default;
        Ctx ctx = FindScenario(c =>
        {
            IReadOnlyList<string> hand = c.Engine.GetHand(c.P(1));
            string room = c.Engine.GetRoomOf(c.P(0))!;
            string? s = hand.FirstOrDefault(IsSuspect);
            string? w = hand.FirstOrDefault(IsWeapon);
            if (s is null || w is null || hand.Contains(room)) return false;
            plan = (s, w);
            return true;
        });

        RollAndStay(ctx);
        var o = Send(ctx, ctx.P(0), MessageType.Suggest, m => { m.Suspect = plan.suspect; m.Weapon = plan.weapon; });

        GameMessage request = Find(o, ctx.P(1), MessageType.DisproveRequest)!;
        Assert.AreEqual(2, request.Options!.Count);
        Assert.AreEqual(GamePhase.Disprove, ctx.Engine.Phase);

        // Чужой игрок не может показать карту.
        var wrongPlayer = Send(ctx, ctx.P(2), MessageType.ShowCard, m => m.Card = plan.suspect);
        Assert.IsNotNull(Find(wrongPlayer, ctx.P(2), MessageType.Error));

        // Нельзя показать карту, которая не опровергает предположение.
        string foreign = ctx.Engine.GetHand(ctx.P(1)).First(c => c != plan.suspect && c != plan.weapon);
        var wrongCard = Send(ctx, ctx.P(1), MessageType.ShowCard, m => m.Card = foreign);
        Assert.IsNotNull(Find(wrongCard, ctx.P(1), MessageType.Error));

        // Корректный ответ.
        var shown = Send(ctx, ctx.P(1), MessageType.ShowCard, m => m.Card = plan.weapon);
        Assert.AreEqual(plan.weapon, Find(shown, ctx.P(0), MessageType.CardShown)!.Card);
        Assert.IsNull(Find(shown, ctx.P(3), MessageType.CardShown)!.Card);
        Assert.AreEqual(GamePhase.Action, ctx.Engine.Phase);
    }

    [TestMethod]
    public void Suggest_NobodyCanDisprove_ReportsNoDisproof()
    {
        Ctx ctx = FindScenario(c =>
        {
            string room = c.Engine.GetRoomOf(c.P(0))!;
            return c.Ids.Skip(1).All(id => !c.Engine.GetHand(id).Contains(room));
        });

        Solution solution = ctx.Engine.Solution!;
        RollAndStay(ctx);
        var o = Send(ctx, ctx.P(0), MessageType.Suggest, m => { m.Suspect = solution.Suspect; m.Weapon = solution.Weapon; });

        GameMessage shown = Find(o, ctx.P(0), MessageType.CardShown)!;

        Assert.IsNull(shown.PlayerId);
        Assert.IsNull(shown.Card);
        Assert.AreEqual(GamePhase.Action, ctx.Engine.Phase);
    }

    // ------------------------------------------------------------------
    // Обвинения и победа
    // ------------------------------------------------------------------

    [TestMethod]
    public void Accuse_Correct_EndsGameWithWinner()
    {
        Ctx ctx = Started();
        Solution s = ctx.Engine.Solution!;

        var o = Send(ctx, ctx.P(0), MessageType.Accuse, m => { m.Suspect = s.Suspect; m.Weapon = s.Weapon; m.Room = s.Room; });

        GameMessage over = Find(o, ctx.P(2), MessageType.GameOver)!;
        Assert.AreEqual(ctx.P(0), over.PlayerId);
        Assert.AreEqual("Игрок0", over.Nickname);
        Assert.AreEqual(s.Suspect, over.Suspect);
        Assert.AreEqual(true, Find(o, ctx.P(1), MessageType.AccusationResult)!.Correct);
        Assert.AreEqual(GamePhase.GameOver, ctx.Engine.Phase);
    }

    [TestMethod]
    public void Accuse_Wrong_EliminatesPlayerAndPassesTurn()
    {
        Ctx ctx = Started();
        Solution s = ctx.Engine.Solution!;
        string wrongSuspect = CluedoData.Suspects.First(x => x != s.Suspect);

        var o = Send(ctx, ctx.P(0), MessageType.Accuse, m => { m.Suspect = wrongSuspect; m.Weapon = s.Weapon; m.Room = s.Room; });

        Assert.AreEqual(false, Find(o, ctx.P(1), MessageType.AccusationResult)!.Correct);
        Assert.IsTrue(ctx.Engine.IsEliminated(ctx.P(0)));
        Assert.AreEqual(ctx.P(1), ctx.Engine.CurrentPlayerId);
        Assert.AreEqual(GamePhase.Roll, ctx.Engine.Phase);
        Assert.IsNull(Find(o, ctx.P(1), MessageType.GameOver));
    }

    [TestMethod]
    public void Accuse_Wrong_ResultDoesNotRevealSolution()
    {
        Ctx ctx = Started();
        Solution s = ctx.Engine.Solution!;
        string wrongSuspect = CluedoData.Suspects.First(x => x != s.Suspect);

        var o = Send(ctx, ctx.P(0), MessageType.Accuse, m => { m.Suspect = wrongSuspect; m.Weapon = s.Weapon; m.Room = s.Room; });

        // В сообщении только то, в чём обвинили, а не решение.
        Assert.AreEqual(wrongSuspect, Find(o, ctx.P(1), MessageType.AccusationResult)!.Suspect);
    }

    [TestMethod]
    public void Accuse_LastRemainingPlayerWins()
    {
        Ctx ctx = Started(2, minPlayers: 2);
        Solution s = ctx.Engine.Solution!;
        string wrongSuspect = CluedoData.Suspects.First(x => x != s.Suspect);

        var o = Send(ctx, ctx.P(0), MessageType.Accuse, m => { m.Suspect = wrongSuspect; m.Weapon = s.Weapon; m.Room = s.Room; });

        GameMessage over = Find(o, ctx.P(1), MessageType.GameOver)!;
        Assert.AreEqual(ctx.P(1), over.PlayerId);
        Assert.AreEqual(GamePhase.GameOver, ctx.Engine.Phase);
    }

    [TestMethod]
    public void Accuse_NotYourTurn_ReturnsError()
    {
        Ctx ctx = Started();
        Solution s = ctx.Engine.Solution!;

        var o = Send(ctx, ctx.P(2), MessageType.Accuse, m => { m.Suspect = s.Suspect; m.Weapon = s.Weapon; m.Room = s.Room; });

        Assert.IsNotNull(Find(o, ctx.P(2), MessageType.Error));
        Assert.AreEqual(GamePhase.Roll, ctx.Engine.Phase);
    }

    [TestMethod]
    public void Rematch_HostCanStartNewGameAfterGameOver()
    {
        Ctx ctx = Started();
        Solution s = ctx.Engine.Solution!;
        Send(ctx, ctx.P(0), MessageType.Accuse, m => { m.Suspect = s.Suspect; m.Weapon = s.Weapon; m.Room = s.Room; });

        Send(ctx, ctx.P(0), MessageType.StartGame);

        Assert.AreEqual(GamePhase.Roll, ctx.Engine.Phase);
        Assert.AreEqual(18, ctx.Ids.SelectMany(id => ctx.Engine.GetHand(id)).Count());
    }

    // ------------------------------------------------------------------
    // Отключения
    // ------------------------------------------------------------------

    [TestMethod]
    public void Disconnect_InLobby_RemovesPlayerAndNotifiesOthers()
    {
        Ctx ctx = Lobby(2);

        var o = ctx.Engine.Disconnect(ctx.P(1));

        Assert.AreEqual(1, ctx.Engine.PlayerCount);
        Assert.AreEqual(1, Find(o, ctx.P(0), MessageType.State)!.Players!.Count);
    }

    [TestMethod]
    public void Disconnect_LastPlayer_ResetsSession()
    {
        Ctx ctx = Lobby(1);

        ctx.Engine.Disconnect(ctx.P(0));

        Assert.AreEqual(0, ctx.Engine.PlayerCount);
        Assert.AreEqual(GamePhase.Lobby, ctx.Engine.Phase);
        Assert.IsNull(ctx.Engine.Solution);
    }

    [TestMethod]
    public void Disconnect_CurrentPlayerDuringGame_PassesTurn()
    {
        Ctx ctx = Started();

        var o = ctx.Engine.Disconnect(ctx.P(0));

        Assert.AreEqual(ctx.P(1), ctx.Engine.CurrentPlayerId);
        Assert.IsTrue(ctx.Engine.IsEliminated(ctx.P(0)));
        Assert.IsNull(Find(o, ctx.P(0), MessageType.State));
        Assert.IsNotNull(Find(o, ctx.P(1), MessageType.State));
    }

    [TestMethod]
    public void Disconnect_LeavingPlayerKeepsCards()
    {
        Ctx ctx = Started();
        IReadOnlyList<string> hand = ctx.Engine.GetHand(ctx.P(2));

        ctx.Engine.Disconnect(ctx.P(2));

        CollectionAssert.AreEqual(hand.ToList(), ctx.Engine.GetHand(ctx.P(2)).ToList());
    }

    [TestMethod]
    public void Disconnect_LeavesOnePlayer_ThatPlayerWins()
    {
        Ctx ctx = Started(2, minPlayers: 2);

        var o = ctx.Engine.Disconnect(ctx.P(0));

        Assert.AreEqual(ctx.P(1), Find(o, ctx.P(1), MessageType.GameOver)!.PlayerId);
        Assert.AreEqual(GamePhase.GameOver, ctx.Engine.Phase);
    }

    [TestMethod]
    public void Disconnect_AllPlayers_ResetsToEmptyLobby()
    {
        Ctx ctx = Started();

        foreach (string id in ctx.Ids) ctx.Engine.Disconnect(id);

        Assert.AreEqual(0, ctx.Engine.PlayerCount);
        Assert.AreEqual(GamePhase.Lobby, ctx.Engine.Phase);
    }

    [TestMethod]
    public void Disconnect_DisproverLeaves_ServerRevealsCardForThem()
    {
        (string suspect, string weapon) plan = default;
        Ctx ctx = FindScenario(c =>
        {
            IReadOnlyList<string> hand = c.Engine.GetHand(c.P(1));
            string room = c.Engine.GetRoomOf(c.P(0))!;
            string? s = hand.FirstOrDefault(IsSuspect);
            string? w = hand.FirstOrDefault(IsWeapon);
            if (s is null || w is null || hand.Contains(room)) return false;
            plan = (s, w);
            return true;
        });

        RollAndStay(ctx);
        Send(ctx, ctx.P(0), MessageType.Suggest, m => { m.Suspect = plan.suspect; m.Weapon = plan.weapon; });
        Assert.AreEqual(GamePhase.Disprove, ctx.Engine.Phase);

        var o = ctx.Engine.Disconnect(ctx.P(1));

        Assert.IsNotNull(Find(o, ctx.P(0), MessageType.CardShown)!.Card);
        Assert.AreEqual(GamePhase.Action, ctx.Engine.Phase);
    }
}
