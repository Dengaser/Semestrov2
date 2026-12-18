#pragma warning disable CS0618 // DisplayAlert помечен устаревшим в .NET 10, но работает во всех версиях MAUI

using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Cluedo.Client.Models;
using Cluedo.Client.Services;
using Cluedo.Shared.Game;
using Cluedo.Shared.Models;
using Cluedo.Shared.Protocol;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Layouts;

namespace Cluedo.Client;

public partial class MainPage : ContentPage
{
    private static readonly Regex EmailRegex = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

    private TcpGameClient _client;

    // Очередь входящих сообщений: обрабатываются строго по одному, поэтому
    // анимации не накладываются друг на друга, а интерфейс не блокируется.
    private readonly Channel<GameMessage> _incoming = Channel.CreateUnbounded<GameMessage>();
    private readonly Random _random = new();

    // ----- Локальная копия состояния игры (источник истины — сервер) -----
    private string? _myId;
    private GamePhase _phase = GamePhase.Lobby;
    private List<PlayerInfo> _players = new();
    private string? _currentPlayerId;
    private string? _hostId;
    private int _dice;
    private int _minPlayers = 4;
    private bool _suggestionUsed;
    private Dictionary<string, string> _suspectRooms = new();
    private Dictionary<string, string> _weaponRooms = new();

    // ----- Коллекции для привязки к интерфейсу -----
    private readonly ObservableCollection<PlayerRow> _playerRows = new();
    private readonly ObservableCollection<string> _handRows = new();
    private readonly ObservableCollection<string> _log = new();
    private readonly ObservableCollection<NotebookRow> _notebook = new();

    // ----- Элементы игрового поля -----
    private readonly Dictionary<string, Border> _roomBorders = new();
    private readonly Dictionary<string, FlexLayout> _roomTokens = new();
    private BoxView _ghost = null!;
    private bool _windowHooked;

    public MainPage()
    {
        InitializeComponent();

        HostEntry.Text = DeviceInfo.Platform == DevicePlatform.Android ? "10.0.2.2" : "127.0.0.1";

        SuspectPicker.ItemsSource = CluedoData.Suspects.ToList();
        WeaponPicker.ItemsSource = CluedoData.Weapons.ToList();
        RoomPicker.ItemsSource = CluedoData.Rooms.ToList();

        BindableLayout.SetItemsSource(PlayersStack, _playerRows);
        BindableLayout.SetItemsSource(HandStack, _handRows);
        BindableLayout.SetItemsSource(LogStack, _log);
        BindableLayout.SetItemsSource(NotebookStack, _notebook);

        BuildBoard();
        ResetNotebook();

        _client = CreateClient();
        _ = Task.Run(ProcessIncomingAsync);
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();

        if (!_windowHooked && Window is not null)
        {
            _windowHooked = true;
            Window.Destroying += (_, _) => _client.Dispose();
        }
    }

    private TcpGameClient CreateClient()
    {
        var client = new TcpGameClient();
        client.MessageReceived += message => _incoming.Writer.TryWrite(message);
        client.ConnectionLost += OnConnectionLost;
        return client;
    }

    // ==================================================================
    // Подключение
    // ==================================================================

    private async void ConnectButton_Clicked(object? sender, EventArgs e)
    {
        string nickname = NicknameEntry.Text?.Trim() ?? string.Empty;
        string email = EmailEntry.Text?.Trim() ?? string.Empty;
        string host = HostEntry.Text?.Trim() ?? string.Empty;

        if (nickname.Length < 2 || nickname.Length > 20)
        {
            LoginStatus.Text = "Никнейм должен содержать от 2 до 20 символов.";
            return;
        }

        if (!EmailRegex.IsMatch(email))
        {
            LoginStatus.Text = "Введите корректный адрес электронной почты.";
            return;
        }

        if (host.Length == 0 || !int.TryParse(PortEntry.Text, out int port) || port is < 1 or > 65535)
        {
            LoginStatus.Text = "Проверьте адрес сервера и порт.";
            return;
        }

        LoginStatus.Text = string.Empty;
        ConnectButton.IsEnabled = false;
        BusyIndicator.IsRunning = true;

        try
        {
            if (!_client.IsConnected)
            {
                await _client.ConnectAsync(host, port);
            }

            await _client.JoinAsync(nickname, email);
            // Дальше ждём Welcome (успех) или Error (например, ник занят).
        }
        catch (Exception ex)
        {
            LoginStatus.Text = $"Не удалось подключиться: {ex.Message}";
            ConnectButton.IsEnabled = true;
            BusyIndicator.IsRunning = false;
        }
    }

    private void OnConnectionLost(string reason)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            AddLog("⚠ " + reason);
            await DisplayAlert("Соединение потеряно", reason, "OK");
            ReturnToLogin();
        });
    }

    private void ReturnToLogin()
    {
        _client.Dispose();
        _client = CreateClient();

        _myId = null;
        _phase = GamePhase.Lobby;
        _players = new List<PlayerInfo>();
        _suspectRooms = new Dictionary<string, string>();
        _weaponRooms = new Dictionary<string, string>();
        _currentPlayerId = null;
        _hostId = null;

        _playerRows.Clear();
        _handRows.Clear();
        _log.Clear();
        ResetNotebook();
        RefreshBoard();

        RevealOverlay.IsVisible = false;
        WinnerOverlay.IsVisible = false;
        DisprovePanel.IsVisible = false;

        GameLayout.IsVisible = false;
        LoginLayout.IsVisible = true;
        ConnectButton.IsEnabled = true;
        BusyIndicator.IsRunning = false;
    }

    // ==================================================================
    // Обработка сообщений сервера
    // ==================================================================

    private async Task ProcessIncomingAsync()
    {
        await foreach (GameMessage message in _incoming.Reader.ReadAllAsync())
        {
            try
            {
                await MainThread.InvokeOnMainThreadAsync(() => HandleMessageAsync(message));
            }
            catch (Exception ex)
            {
                MainThread.BeginInvokeOnMainThread(() => AddLog($"⚠ Ошибка обработки сообщения: {ex.Message}"));
            }
        }
    }

    private async Task HandleMessageAsync(GameMessage m)
    {
        switch (m.Type)
        {
            case MessageType.Welcome: OnWelcome(m); break;
            case MessageType.Error: OnError(m); break;
            case MessageType.State: ApplyState(m); break;
            case MessageType.GameStarted: OnGameStarted(m); break;
            case MessageType.DiceRolled: await OnDiceRolledAsync(m); break;
            case MessageType.PlayerMoved: await OnPlayerMovedAsync(m); break;
            case MessageType.SuggestionMade: await OnSuggestionMadeAsync(m); break;
            case MessageType.DisproveRequest: OnDisproveRequest(m); break;
            case MessageType.CardShown: await OnCardShownAsync(m); break;
            case MessageType.AccusationResult: await OnAccusationResultAsync(m); break;
            case MessageType.GameOver: await OnGameOverAsync(m); break;
        }
    }

    private void OnWelcome(GameMessage m)
    {
        _myId = m.PlayerId;
        BusyIndicator.IsRunning = false;
        LoginLayout.IsVisible = false;
        GameLayout.IsVisible = true;
        AddLog("Вы вошли в игру. Ожидайте остальных игроков.");
    }

    private void OnError(GameMessage m)
    {
        string text = m.Text ?? "Ошибка.";

        if (!GameLayout.IsVisible)
        {
            LoginStatus.Text = text;
            ConnectButton.IsEnabled = true;
            BusyIndicator.IsRunning = false;
        }
        else
        {
            AddLog("⚠ " + text);
        }
    }

    private void ApplyState(GameMessage m)
    {
        _phase = m.Phase ?? GamePhase.Lobby;
        _players = m.Players ?? new List<PlayerInfo>();
        _currentPlayerId = m.CurrentPlayerId;
        _hostId = m.HostId;
        _dice = m.Value ?? 0;
        _suggestionUsed = m.SuggestionUsed ?? false;
        _minPlayers = m.MinPlayers ?? 4;
        _suspectRooms = m.SuspectRooms ?? new Dictionary<string, string>();
        _weaponRooms = m.WeaponRooms ?? new Dictionary<string, string>();

        RebuildPlayers();
        RefreshBoard();
        RefreshControls();

        if (_phase != GamePhase.Disprove)
        {
            DisprovePanel.IsVisible = false;
        }
    }

    private void OnGameStarted(GameMessage m)
    {
        WinnerOverlay.IsVisible = false;
        RevealOverlay.IsVisible = false;
        DiceLabel.Text = "🎲";

        List<string> hand = m.Hand ?? new List<string>();
        _handRows.Clear();
        foreach (string card in hand)
        {
            _handRows.Add($"{card} ({CluedoData.CategoryOf(card)})");
        }

        ResetNotebook(hand);
        AddLog("Игра началась! Ваши карты отмечены в блокноте.");
    }

    private async Task OnDiceRolledAsync(GameMessage m)
    {
        int value = m.Value ?? 1;
        await AnimateDiceAsync(value);
        AddLog($"{NameOf(m.PlayerId)} бросает кубик: {value}.");
    }

    private async Task OnPlayerMovedAsync(GameMessage m)
    {
        if (m.PlayerId is not null && m.Room is not null)
        {
            await AnimateMoveAsync(m.PlayerId, m.Room);
            AddLog($"{NameOf(m.PlayerId)} идёт в комнату «{m.Room}».");
        }
    }

    private async Task OnSuggestionMadeAsync(GameMessage m)
    {
        AddLog($"{NameOf(m.PlayerId)} предполагает: {m.Suspect}, {m.Weapon}, «{m.Room}».");

        if (m.Room is not null && _roomBorders.TryGetValue(m.Room, out Border? border))
        {
            await border.ScaleTo(1.08, 180, Easing.CubicOut);
            await border.ScaleTo(1.0, 180, Easing.CubicIn);
        }
    }

    private void OnDisproveRequest(GameMessage m)
    {
        List<string> options = m.Options ?? new List<string>();

        DisproveLabel.Text =
            $"{NameOf(m.PlayerId)} предполагает: {m.Suspect}, {m.Weapon}, «{m.Room}». Покажите одну карту:";
        DisproveButtons.Children.Clear();

        foreach (string card in options)
        {
            var button = new Button { Text = card, Margin = 4 };
            button.Clicked += async (_, _) =>
            {
                DisprovePanel.IsVisible = false;
                await SendSafeAsync(() => _client.ShowCardAsync(card));
            };
            DisproveButtons.Children.Add(button);
        }

        DisprovePanel.IsVisible = true;
        AddLog("Вам нужно опровергнуть предположение — выберите карту.");
    }

    private async Task OnCardShownAsync(GameMessage m)
    {
        DisprovePanel.IsVisible = false;

        if (m.PlayerId is null)
        {
            AddLog("Никто не смог опровергнуть предположение!");
            return;
        }

        string who = NameOf(m.PlayerId);

        if (m.Card is not null)
        {
            AddLog($"{who} показал вам карту: {m.Card}.");
            MarkNotebook(m.Card);
            await ShowRevealAsync(m.Card, who);
        }
        else
        {
            AddLog($"{who} опроверг предположение игрока {NameOf(m.TargetId)} (карта скрыта).");
        }
    }

    private async Task OnAccusationResultAsync(GameMessage m)
    {
        string who = NameOf(m.PlayerId);
        string accusation = $"{m.Suspect}, {m.Weapon}, «{m.Room}»";

        if (m.Correct == true)
        {
            AddLog($"{who} обвиняет: {accusation} — это верно!");
            return;
        }

        AddLog($"{who} обвиняет: {accusation} — неверно, игрок выбывает.");

        if (m.PlayerId == _myId)
        {
            await DisplayAlert("Обвинение неверно",
                "Вы выбываете, но ваши карты по-прежнему участвуют в опровержениях.", "OK");
        }
    }

    private async Task OnGameOverAsync(GameMessage m)
    {
        bool hasWinner = m.PlayerId is not null;
        bool iWon = hasWinner && m.PlayerId == _myId;

        WinnerLabel.Text = hasWinner
            ? (iWon ? $"🎉 Победа, {m.Nickname}! Это вы!" : $"🏆 Победил игрок {m.Nickname}!")
            : "Дело осталось нераскрытым";

        SolutionLabel.Text =
            $"{m.Text}\n\nУбийца: {m.Suspect}\nОружие: {m.Weapon}\nМесто: «{m.Room}»";
        NewGameButton.IsVisible = _hostId == _myId;

        AddLog(hasWinner ? $"Победитель: {m.Nickname}. Убийца — {m.Suspect}, {m.Weapon}, «{m.Room}»."
                         : "Игра окончена без победителя.");

        await ShowWinnerAsync();
    }

    // ==================================================================
    // Анимации (привязаны к игровой логике)
    // ==================================================================

    /// <summary>Анимация 1: бросок кубика.</summary>
    private async Task AnimateDiceAsync(int value)
    {
        for (int i = 1; i <= 10; i++)
        {
            DiceLabel.Text = $"🎲 {_random.Next(1, 7)}";
            await DiceLabel.RotateTo(i * 36, 70);
        }

        DiceLabel.Rotation = 0;
        DiceLabel.Text = $"🎲 {value}";
        await DiceLabel.ScaleTo(1.5, 150, Easing.CubicOut);
        await DiceLabel.ScaleTo(1.0, 150, Easing.CubicIn);
    }

    /// <summary>Анимация 2: фишка игрока плавно перемещается из комнаты в комнату.</summary>
    private async Task AnimateMoveAsync(string playerId, string toRoom)
    {
        PlayerInfo? player = _players.FirstOrDefault(p => p.Id == playerId);
        if (player is null ||
            !_suspectRooms.TryGetValue(player.Character, out string? fromRoom) ||
            fromRoom == toRoom ||
            !_roomBorders.TryGetValue(fromRoom, out Border? fromBorder) ||
            !_roomBorders.TryGetValue(toRoom, out Border? toBorder) ||
            fromBorder.Width <= 0 || toBorder.Width <= 0)
        {
            return;
        }

        // Пока фишка «летит», в комнате отправления её не рисуем.
        RefreshBoard(hiddenSuspect: player.Character);

        _ghost.Color = Color.FromArgb(player.Color);
        _ghost.TranslationX = fromBorder.X + fromBorder.Width / 2 - 13;
        _ghost.TranslationY = fromBorder.Y + fromBorder.Height / 2 - 13;
        _ghost.IsVisible = true;

        await _ghost.TranslateTo(
            toBorder.X + toBorder.Width / 2 - 13,
            toBorder.Y + toBorder.Height / 2 - 13,
            700,
            Easing.CubicInOut);

        _ghost.IsVisible = false;
    }

    /// <summary>Анимация 3: переворот карты, которую показал соперник.</summary>
    private async Task ShowRevealAsync(string card, string byPlayer)
    {
        RevealCaption.Text = $"{byPlayer} показывает вам карту";
        RevealCardLabel.Text = "?";
        RevealCardBorder.RotationY = 0;
        RevealOverlay.Opacity = 0;
        RevealOverlay.IsVisible = true;

        await RevealOverlay.FadeTo(1, 200);
        await RevealCardBorder.RotateYTo(90, 250, Easing.CubicIn);
        RevealCardLabel.Text = card;
        await RevealCardBorder.RotateYTo(0, 250, Easing.CubicOut);
    }

    /// <summary>Анимация 4: появление и «покачивание» кубка победителя.</summary>
    private async Task ShowWinnerAsync()
    {
        WinnerBorder.Scale = 0;
        WinnerOverlay.IsVisible = true;

        await WinnerBorder.ScaleTo(1.15, 350, Easing.SpringOut);
        await WinnerBorder.ScaleTo(1.0, 150);

        for (int i = 0; i < 3; i++)
        {
            await TrophyLabel.RotateTo(-14, 120);
            await TrophyLabel.RotateTo(14, 120);
        }

        await TrophyLabel.RotateTo(0, 120);
    }

    private void RevealCloseButton_Clicked(object? sender, EventArgs e) => RevealOverlay.IsVisible = false;

    private void WinnerCloseButton_Clicked(object? sender, EventArgs e) => WinnerOverlay.IsVisible = false;

    // ==================================================================
    // Команды игрока
    // ==================================================================

    private async void StartButton_Clicked(object? sender, EventArgs e)
    {
        WinnerOverlay.IsVisible = false;
        await SendSafeAsync(() => _client.StartGameAsync());
    }

    private async void RollButton_Clicked(object? sender, EventArgs e) =>
        await SendSafeAsync(() => _client.RollDiceAsync());

    private async void EndTurnButton_Clicked(object? sender, EventArgs e) =>
        await SendSafeAsync(() => _client.EndTurnAsync());

    private async void SuggestButton_Clicked(object? sender, EventArgs e)
    {
        if (SuspectPicker.SelectedItem is not string suspect || WeaponPicker.SelectedItem is not string weapon)
        {
            AddLog("⚠ Выберите подозреваемого и оружие.");
            return;
        }

        await SendSafeAsync(() => _client.SuggestAsync(suspect, weapon));
    }

    private async void AccuseButton_Clicked(object? sender, EventArgs e)
    {
        if (SuspectPicker.SelectedItem is not string suspect ||
            WeaponPicker.SelectedItem is not string weapon ||
            RoomPicker.SelectedItem is not string room)
        {
            AddLog("⚠ Для обвинения выберите подозреваемого, оружие и комнату.");
            return;
        }

        bool confirmed = await DisplayAlert(
            "Обвинение",
            $"{suspect}, {weapon}, «{room}».\nЕсли вы ошибётесь, вы выбываете из игры. Продолжить?",
            "Обвинить", "Отмена");

        if (confirmed)
        {
            await SendSafeAsync(() => _client.AccuseAsync(suspect, weapon, room));
        }
    }

    private async Task OnRoomTappedAsync(string room)
    {
        if (_phase != GamePhase.Move || _currentPlayerId != _myId)
        {
            return;
        }

        string? myRoom = MyRoom();
        if (myRoom is null)
        {
            return;
        }

        if (!Board.CanReach(myRoom, room, _dice))
        {
            AddLog($"⚠ В «{room}» не добраться с таким броском.");
            return;
        }

        await SendSafeAsync(() => _client.MoveToAsync(room));
    }

    private async Task SendSafeAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            AddLog($"⚠ Не удалось отправить: {ex.Message}");
        }
    }

    // ==================================================================
    // Отрисовка
    // ==================================================================

    private void BuildBoard()
    {
        for (int i = 0; i < CluedoData.Rooms.Length; i++)
        {
            string room = CluedoData.Rooms[i];
            string? passage = Board.SecretPassageFrom(room);

            var tokens = new FlexLayout
            {
                Wrap = FlexWrap.Wrap,
                JustifyContent = FlexJustify.Center,
                AlignItems = FlexAlignItems.Center
            };

            var content = new VerticalStackLayout
            {
                Spacing = 2,
                VerticalOptions = LayoutOptions.Center,
                Children =
                {
                    new Label
                    {
                        Text = room,
                        FontSize = 14,
                        FontAttributes = FontAttributes.Bold,
                        TextColor = Colors.Black,
                        HorizontalOptions = LayoutOptions.Center
                    },
                    new Label
                    {
                        Text = passage is null ? string.Empty : $"тайный ход → {passage}",
                        FontSize = 9,
                        TextColor = Colors.DimGray,
                        HorizontalOptions = LayoutOptions.Center
                    },
                    tokens
                }
            };

            var border = new Border
            {
                BackgroundColor = Color.FromArgb("#F5ECD7"),
                Stroke = Colors.SaddleBrown,
                StrokeThickness = 1.5,
                StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(10) },
                Padding = 4,
                Content = content
            };

            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) => await OnRoomTappedAsync(room);
            border.GestureRecognizers.Add(tap);

            Grid.SetRow(border, i / Board.Size);
            Grid.SetColumn(border, i % Board.Size);
            BoardGrid.Children.Add(border);

            _roomBorders[room] = border;
            _roomTokens[room] = tokens;
        }

        // «Призрачная» фишка для анимации перемещения лежит поверх всего поля.
        _ghost = new BoxView
        {
            WidthRequest = 26,
            HeightRequest = 26,
            CornerRadius = 13,
            HorizontalOptions = LayoutOptions.Start,
            VerticalOptions = LayoutOptions.Start,
            IsVisible = false,
            InputTransparent = true
        };
        Grid.SetRowSpan(_ghost, Board.Size);
        Grid.SetColumnSpan(_ghost, Board.Size);
        BoardGrid.Children.Add(_ghost);
    }

    private void RefreshBoard(string? hiddenSuspect = null)
    {
        string? myRoom = MyRoom();
        bool selecting = _phase == GamePhase.Move && _currentPlayerId == _myId && myRoom is not null;
        bool inGame = _phase is not (GamePhase.Lobby or GamePhase.GameOver);

        foreach (string room in CluedoData.Rooms)
        {
            FlexLayout tokens = _roomTokens[room];
            tokens.Children.Clear();

            foreach (string suspect in CluedoData.Suspects)
            {
                if (suspect != hiddenSuspect &&
                    _suspectRooms.TryGetValue(suspect, out string? suspectRoom) &&
                    suspectRoom == room)
                {
                    tokens.Children.Add(CreateToken(suspect));
                }
            }

            foreach (string weapon in CluedoData.Weapons)
            {
                if (_weaponRooms.TryGetValue(weapon, out string? weaponRoom) && weaponRoom == room)
                {
                    tokens.Children.Add(new Label
                    {
                        Text = weapon,
                        FontSize = 10,
                        TextColor = Colors.Black,
                        BackgroundColor = Color.FromArgb("#E0D2B0"),
                        Padding = new Thickness(4, 1),
                        Margin = 2
                    });
                }
            }

            Border border = _roomBorders[room];
            if (selecting && Board.CanReach(myRoom!, room, _dice))
            {
                border.Stroke = Colors.LimeGreen;
                border.StrokeThickness = 4;
            }
            else if (inGame && room == myRoom)
            {
                border.Stroke = Colors.DodgerBlue;
                border.StrokeThickness = 3;
            }
            else
            {
                border.Stroke = Colors.SaddleBrown;
                border.StrokeThickness = 1.5;
            }
        }
    }

    private Border CreateToken(string suspect)
    {
        bool isPlayer = _players.Any(p => p.Character == suspect);
        string lastWord = suspect.Split(' ').Last();

        var token = new Border
        {
            WidthRequest = 26,
            HeightRequest = 26,
            Margin = 2,
            BackgroundColor = Color.FromArgb(CluedoData.CharacterColors[suspect]),
            Stroke = isPlayer ? Colors.Black : Colors.Transparent,
            StrokeThickness = isPlayer ? 2 : 0,
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(13) },
            Content = new Label
            {
                Text = lastWord[..Math.Min(2, lastWord.Length)],
                TextColor = Colors.White,
                FontSize = 11,
                FontAttributes = FontAttributes.Bold,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center
            }
        };

        ToolTipProperties.SetText(token, suspect);
        return token;
    }

    private void RebuildPlayers()
    {
        _playerRows.Clear();

        foreach (PlayerInfo p in _players)
        {
            string marker = p.Id == _currentPlayerId ? "▶ " : string.Empty;
            string you = p.Id == _myId ? " (вы)" : string.Empty;
            string status = !p.IsConnected ? " — отключён" : p.IsEliminated ? " — выбыл" : string.Empty;
            string cards = p.CardCount > 0 ? $" · карт: {p.CardCount}" : string.Empty;

            _playerRows.Add(new PlayerRow
            {
                Title = $"{marker}{p.Nickname}{you}",
                Subtitle = $"{p.Character} · {p.Email}{cards}{status}",
                Color = Color.FromArgb(p.Color)
            });
        }
    }

    private void RefreshControls()
    {
        bool lobby = _phase == GamePhase.Lobby;
        bool over = _phase == GamePhase.GameOver;
        bool playing = !lobby && !over;
        bool myTurn = playing && _currentPlayerId == _myId;
        int connected = _players.Count(p => p.IsConnected);

        StatusLabel.Text = BuildStatus();

        StartButton.IsVisible = (lobby || over) && _hostId == _myId;
        StartButton.IsEnabled = connected >= _minPlayers;
        StartButton.Text = over ? "Новая игра" : $"Начать игру ({connected}/{_minPlayers})";

        RollButton.IsVisible = myTurn && _phase == GamePhase.Roll;

        bool canChooseCards = myTurn && _phase != GamePhase.Disprove;
        SuspectPicker.IsVisible = canChooseCards;
        WeaponPicker.IsVisible = canChooseCards;
        RoomPicker.IsVisible = canChooseCards;
        AccuseButton.IsVisible = canChooseCards;

        SuggestButton.IsVisible = myTurn && _phase == GamePhase.Action && !_suggestionUsed;
        EndTurnButton.IsVisible = myTurn && _phase == GamePhase.Action;
    }

    private string BuildStatus()
    {
        string current = NameOf(_currentPlayerId);
        bool mine = _currentPlayerId == _myId;

        return _phase switch
        {
            GamePhase.Lobby => $"Ожидание игроков: {_players.Count(p => p.IsConnected)}/{_minPlayers}",
            GamePhase.Roll => mine ? "Ваш ход: бросьте кубик" : $"Ход игрока {current}: бросает кубик",
            GamePhase.Move => mine
                ? $"Выберите комнату (кубик: {_dice}, доступные подсвечены)"
                : $"{current} выбирает комнату",
            GamePhase.Action => mine
                ? "Предположите, обвините или завершите ход"
                : $"{current} размышляет…",
            GamePhase.Disprove => "Ждём, пока игрок покажет карту…",
            GamePhase.GameOver => "Игра окончена",
            _ => string.Empty
        };
    }

    private void ResetNotebook(IEnumerable<string>? marked = null)
    {
        var set = new HashSet<string>(marked ?? Array.Empty<string>());
        _notebook.Clear();

        foreach (string card in CluedoData.AllCards)
        {
            _notebook.Add(new NotebookRow
            {
                Card = card,
                Display = $"{card} ({CluedoData.CategoryOf(card)})",
                Marked = set.Contains(card)
            });
        }
    }

    private void MarkNotebook(string card)
    {
        List<string> marked = _notebook.Where(n => n.Marked).Select(n => n.Card).Append(card).ToList();
        ResetNotebook(marked);
    }

    private void AddLog(string text)
    {
        _log.Add($"[{DateTime.Now:HH:mm:ss}] {text}");
        while (_log.Count > 100)
        {
            _log.RemoveAt(0);
        }

        _ = ScrollLogAsync();
    }

    private async Task ScrollLogAsync()
    {
        try
        {
            await Task.Delay(50);
            await LogScroll.ScrollToAsync(LogStack, ScrollToPosition.End, false);
        }
        catch
        {
            // Прокрутка журнала не критична.
        }
    }

    private string NameOf(string? playerId) =>
        _players.FirstOrDefault(p => p.Id == playerId)?.Nickname ?? "Игрок";

    private string? MyRoom()
    {
        PlayerInfo? me = _players.FirstOrDefault(p => p.Id == _myId);
        return me is not null && _suspectRooms.TryGetValue(me.Character, out string? room) ? room : null;
    }
}
