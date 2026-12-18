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
    private Dictionary<string, string> _suspectPositions = new();
    private Dictionary<string, string> _weaponRooms = new();

    // ----- Коллекции для привязки к интерфейсу -----
    private readonly ObservableCollection<PlayerRow> _playerRows = new();
    private readonly ObservableCollection<string> _handRows = new();
    private readonly ObservableCollection<string> _log = new();
    private readonly ObservableCollection<NotebookRow> _notebook = new();

    // ----- Элементы игрового поля -----
    private readonly Dictionary<string, Border> _roomBorders = new();
    private readonly Dictionary<string, FlexLayout> _roomTokens = new();
    private readonly Dictionary<string, Border> _tiles = new();
    private readonly Dictionary<string, Color> _tileBaseColors = new();
    private readonly List<View> _cellTokens = new();
    private Grid _cells = null!;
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
        _suspectPositions = new Dictionary<string, string>();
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
        _suspectPositions = m.SuspectPositions ?? new Dictionary<string, string>();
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
        if (m.PlayerId is not null && m.Position is not null)
        {
            await AnimateMoveAsync(m.PlayerId, m.Position);

            string where = Board.IsRoom(m.Position) ? $"идёт в комнату «{m.Position}»" : "перемещается по холлу";
            AddLog($"{NameOf(m.PlayerId)} {where}.");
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
            DiceLabel.Text = $"🎲 {_random.Next(2, 13)}";
            await DiceLabel.RotateTo(i * 36, 70);
        }

        DiceLabel.Rotation = 0;
        DiceLabel.Text = $"🎲 {value}";
        await DiceLabel.ScaleTo(1.5, 150, Easing.CubicOut);
        await DiceLabel.ScaleTo(1.0, 150, Easing.CubicIn);
    }

    /// <summary>Анимация 2: фишка шаг за шагом идёт по клеткам холла и входит в комнату через дверь.</summary>
    private async Task AnimateMoveAsync(string playerId, string toPosition)
    {
        PlayerInfo? player = _players.FirstOrDefault(p => p.Id == playerId);
        if (player is null ||
            !_suspectPositions.TryGetValue(player.Character, out string? fromPosition) ||
            fromPosition == toPosition ||
            BoardGrid.Width <= 0)
        {
            return;
        }

        // Тот же поиск пути, что и на сервере: чужие фишки на клетках холла обходим.
        HashSet<string> blocked = BlockedCells(exceptPlayerId: playerId);
        IReadOnlyList<string> path = Board.FindPath(fromPosition, toPosition, blocked)
                                     ?? new[] { toPosition }; // тайный ход — по прямой

        // Пока фишка «идёт», на её старом месте её не рисуем.
        RefreshBoard(hiddenSuspect: player.Character);

        (double x, double y) = CenterOf(fromPosition);
        _ghost.Color = Color.FromArgb(player.Color);
        _ghost.TranslationX = x - 11;
        _ghost.TranslationY = y - 11;
        _ghost.IsVisible = true;

        foreach (string step in path)
        {
            (x, y) = CenterOf(step);
            await _ghost.TranslateTo(x - 11, y - 11, Board.IsRoom(step) ? 220u : 90u, Easing.Linear);
        }

        _ghost.IsVisible = false;
    }

    /// <summary>Центр клетки или комнаты в координатах поля.</summary>
    private (double X, double Y) CenterOf(string position)
    {
        if (_roomBorders.TryGetValue(position, out Border? border))
        {
            return (border.X + border.Width / 2, border.Y + border.Height / 2);
        }

        if (Board.TryParseCell(position, out int row, out int col))
        {
            double cellWidth = BoardGrid.Width / Board.Cols;
            double cellHeight = BoardGrid.Height / Board.Rows;
            return ((col + 0.5) * cellWidth, (row + 0.5) * cellHeight);
        }

        return (0, 0);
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

    private async Task OnPositionTappedAsync(string position)
    {
        if (_phase is GamePhase.Lobby or GamePhase.GameOver || _currentPlayerId != _myId)
        {
            return;
        }

        string? myPosition = MyPosition();
        if (myPosition is null)
        {
            return;
        }

        // До броска кубиков можно нажать на комнату на другом конце тайного хода.
        if (_phase == GamePhase.Roll)
        {
            if (Board.SecretPassageFrom(myPosition) == position)
            {
                await SendSafeAsync(() => _client.MoveToAsync(position));
            }
            return;
        }

        if (_phase != GamePhase.Move)
        {
            return;
        }

        if (!Board.Reachable(myPosition, _dice, BlockedCells()).Contains(position))
        {
            AddLog("⚠ Туда не дойти с таким броском (подсвечены доступные клетки).");
            return;
        }

        await SendSafeAsync(() => _client.MoveToAsync(position));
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

    // Цвета комнат повторяют настоящее поле.
    private static readonly Dictionary<string, string> RoomColors = new()
    {
        ["Спальня"] = "#C99A3E",
        ["Ванная"] = "#A9C7D6",
        ["Кабинет"] = "#5E8B4E",
        ["Кухня"] = "#4468B0",
        ["Игровая"] = "#D8C23C",
        ["Столовая"] = "#A12C2C",
        ["Гараж"] = "#9A9A9A",
        ["Патио"] = "#B9B3A4",
        ["Гостиная"] = "#7A5638"
    };

    private static readonly Color DefaultStroke = Color.FromArgb("#E3B778");
    private static readonly Color TileLight = Color.FromArgb("#9AA6A8");
    private static readonly Color TileDark = Color.FromArgb("#869294");
    private static readonly Color ReachableTile = Color.FromArgb("#9BE8A8");

    private void AddToBoard(View view, Rect bounds)
    {
        // В AbsoluteLayout с пропорциональными флагами X и Y считаются от свободного места,
        // поэтому переводим «долю поля» в такое значение.
        double x = bounds.Width >= 1 ? 0 : bounds.X / (1 - bounds.Width);
        double y = bounds.Height >= 1 ? 0 : bounds.Y / (1 - bounds.Height);

        AbsoluteLayout.SetLayoutBounds(view, new Rect(x, y, bounds.Width, bounds.Height));
        AbsoluteLayout.SetLayoutFlags(view, AbsoluteLayoutFlags.All);
        BoardGrid.Children.Add(view);
    }

    private static string DoorArrow(int row, int col, string room)
    {
        if (Board.RoomAt(row + 1, col) == room) return "▼";
        if (Board.RoomAt(row - 1, col) == room) return "▲";
        if (Board.RoomAt(row, col - 1) == room) return "◀";
        return "▶";
    }

    private void BuildBoard()
    {
        // Поле всегда квадратное, как настоящее.
        BoardHost.SizeChanged += (_, _) =>
        {
            double side = Math.Min(BoardHost.Width, BoardHost.Height);
            if (side > 0)
            {
                BoardGrid.WidthRequest = side;
                BoardGrid.HeightRequest = side;
            }
        };

        // Сетка 24x24 на всё поле: плитки холла, двери, комнаты и фишки лежат в её ячейках.
        _cells = new Grid { RowSpacing = 0, ColumnSpacing = 0 };
        for (int i = 0; i < Board.Rows; i++) _cells.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        for (int i = 0; i < Board.Cols; i++) _cells.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        AddToBoard(_cells, new Rect(0, 0, 1, 1));

        // Плитки холла. Двери окрашены в цвет комнаты и помечены стрелкой в сторону входа.
        for (int row = 0; row < Board.Rows; row++)
        {
            for (int col = 0; col < Board.Cols; col++)
            {
                if (!Board.IsWalkable(row, col)) continue;

                string position = Board.Encode(row, col);
                string? doorRoom = Board.DoorRoomAt(row, col);

                var tile = new Border
                {
                    StrokeThickness = 0.6,
                    Stroke = Color.FromArgb("#66000000"),
                    BackgroundColor = (row + col) % 2 == 0 ? TileLight : TileDark
                };

                if (doorRoom is not null)
                {
                    tile.BackgroundColor = Color.FromArgb(RoomColors[doorRoom]);
                    tile.StrokeThickness = 2;
                    tile.Stroke = Colors.White;
                    tile.Content = new Label
                    {
                        Text = DoorArrow(row, col, doorRoom),
                        TextColor = Colors.White,
                        FontSize = 10,
                        FontAttributes = FontAttributes.Bold,
                        HorizontalOptions = LayoutOptions.Center,
                        VerticalOptions = LayoutOptions.Center
                    };
                }

                var tap = new TapGestureRecognizer();
                tap.Tapped += async (_, _) => await OnPositionTappedAsync(position);
                tile.GestureRecognizers.Add(tap);

                Grid.SetRow(tile, row);
                Grid.SetColumn(tile, col);
                _cells.Children.Add(tile);

                _tiles[position] = tile;
                _tileBaseColors[position] = tile.BackgroundColor;
            }
        }

        // Центральный блок с логотипом.
        var logo = new Border
        {
            BackgroundColor = Color.FromArgb("#1B1B1B"),
            Stroke = Colors.White,
            StrokeThickness = 2,
            Content = new Label
            {
                Text = "CLUEDO",
                TextColor = Colors.White,
                FontSize = 16,
                FontAttributes = FontAttributes.Bold,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center
            }
        };
        Grid.SetRow(logo, 11);
        Grid.SetRowSpan(logo, 4);
        Grid.SetColumn(logo, 10);
        Grid.SetColumnSpan(logo, 5);
        _cells.Children.Add(logo);

        // Комнаты.
        foreach (RoomShape shape in Board.RoomShapes)
        {
            string room = shape.Name;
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
                        FontSize = 12,
                        FontAttributes = FontAttributes.Bold,
                        TextColor = Colors.Black,
                        BackgroundColor = Color.FromArgb("#D9FFFFFF"),
                        Padding = new Thickness(6, 1),
                        HorizontalOptions = LayoutOptions.Center
                    },
                    tokens
                }
            };

            if (passage is not null)
            {
                content.Children.Insert(1, new Label
                {
                    Text = $"🪜 тайный ход → {passage}",
                    FontSize = 9,
                    TextColor = Colors.Black,
                    BackgroundColor = Color.FromArgb("#B3FFFFFF"),
                    Padding = new Thickness(4, 0),
                    HorizontalOptions = LayoutOptions.Center
                });
            }

            var border = new Border
            {
                BackgroundColor = Color.FromArgb(RoomColors[room]),
                Stroke = DefaultStroke,
                StrokeThickness = 3,
                StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(6) },
                Padding = 2,
                Content = content
            };

            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) => await OnPositionTappedAsync(room);
            border.GestureRecognizers.Add(tap);

            Grid.SetRow(border, shape.Row);
            Grid.SetRowSpan(border, shape.Height);
            Grid.SetColumn(border, shape.Col);
            Grid.SetColumnSpan(border, shape.Width);
            _cells.Children.Add(border);

            _roomBorders[room] = border;
            _roomTokens[room] = tokens;
        }

        // «Призрачная» фишка для анимации перемещения лежит поверх всего поля.
        _ghost = new BoxView
        {
            CornerRadius = 11,
            IsVisible = false,
            InputTransparent = true
        };
        AbsoluteLayout.SetLayoutBounds(_ghost, new Rect(0, 0, 22, 22));
        AbsoluteLayout.SetLayoutFlags(_ghost, AbsoluteLayoutFlags.None);
        BoardGrid.Children.Add(_ghost);
    }

    private void RefreshBoard(string? hiddenSuspect = null)
    {
        string? myPosition = MyPosition();
        bool inGame = _phase is not (GamePhase.Lobby or GamePhase.GameOver);
        bool myTurn = inGame && _currentPlayerId == _myId && myPosition is not null;

        // Что подсвечивать: после броска — все доступные клетки и комнаты, до броска — тайный ход.
        HashSet<string> reachable = myTurn && _phase == GamePhase.Move
            ? Board.Reachable(myPosition!, _dice, BlockedCells())
            : new HashSet<string>();
        string? passage = myTurn && _phase == GamePhase.Roll ? Board.SecretPassageFrom(myPosition!) : null;

        // Плитки холла.
        foreach (KeyValuePair<string, Border> entry in _tiles)
        {
            bool isReachable = reachable.Contains(entry.Key);
            bool isDoor = Board.TryParseCell(entry.Key, out int r, out int c) && Board.DoorRoomAt(r, c) is not null;

            entry.Value.BackgroundColor = isReachable && !isDoor ? ReachableTile : _tileBaseColors[entry.Key];
            entry.Value.Stroke = isReachable ? Colors.LimeGreen : (isDoor ? Colors.White : Color.FromArgb("#66000000"));
            entry.Value.StrokeThickness = isReachable ? 3 : (isDoor ? 2 : 0.6);
        }

        // Фишки на клетках холла рисуем заново.
        foreach (View token in _cellTokens)
        {
            _cells.Children.Remove(token);
        }
        _cellTokens.Clear();

        foreach (string room in CluedoData.Rooms)
        {
            FlexLayout tokens = _roomTokens[room];
            tokens.Children.Clear();

            foreach (string suspect in CluedoData.Suspects)
            {
                if (suspect != hiddenSuspect &&
                    _suspectPositions.TryGetValue(suspect, out string? position) &&
                    position == room)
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
            if (reachable.Contains(room))
            {
                border.Stroke = Colors.LimeGreen;
                border.StrokeThickness = 5;
            }
            else if (room == passage)
            {
                border.Stroke = Colors.Orange;
                border.StrokeThickness = 5;
            }
            else if (inGame && room == myPosition)
            {
                border.Stroke = Colors.DodgerBlue;
                border.StrokeThickness = 4;
            }
            else
            {
                border.Stroke = DefaultStroke;
                border.StrokeThickness = 3;
            }
        }

        foreach (string suspect in CluedoData.Suspects)
        {
            if (suspect != hiddenSuspect &&
                _suspectPositions.TryGetValue(suspect, out string? position) &&
                Board.TryParseCell(position, out int row, out int col))
            {
                View token = CreateCellToken(suspect, row, col);
                _cells.Children.Add(token);
                _cellTokens.Add(token);
            }
        }
    }

    private Border CreateCellToken(string suspect, int row, int col)
    {
        bool isPlayer = _players.Any(p => p.Character == suspect);
        string lastWord = suspect.Split(' ').Last();

        var token = new Border
        {
            Margin = 1,
            BackgroundColor = Color.FromArgb(CluedoData.CharacterColors[suspect]),
            Stroke = isPlayer ? Colors.Black : Colors.Transparent,
            StrokeThickness = isPlayer ? 2 : 0,
            StrokeShape = new Ellipse(),
            Content = new Label
            {
                Text = lastWord[..Math.Min(2, lastWord.Length)],
                TextColor = Colors.White,
                FontSize = 8,
                FontAttributes = FontAttributes.Bold,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center
            }
        };

        Grid.SetRow(token, row);
        Grid.SetColumn(token, col);
        ToolTipProperties.SetText(token, suspect);

        // Нажатие на фишку должно «проваливаться» на плитку под ней.
        token.InputTransparent = true;
        return token;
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
            GamePhase.Roll => mine ? RollStatus() : $"Ход игрока {current}: бросает кубики",
            GamePhase.Move => mine
                ? $"Выпало {_dice}: нажмите на подсвеченную клетку или комнату"
                : $"{current} выбирает, куда идти",
            GamePhase.Action => mine
                ? "Предположите, обвините или завершите ход"
                : $"{current} размышляет…",
            GamePhase.Disprove => "Ждём, пока игрок покажет карту…",
            GamePhase.GameOver => "Игра окончена",
            _ => string.Empty
        };
    }

    private string RollStatus()
    {
        string? passage = MyPosition() is { } position ? Board.SecretPassageFrom(position) : null;
        return passage is null
            ? "Ваш ход: бросьте кубики"
            : $"Ваш ход: бросьте кубики или нажмите на «{passage}» — тайный ход";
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

    private string? MyPosition()
    {
        PlayerInfo? me = _players.FirstOrDefault(p => p.Id == _myId);
        return me is not null && _suspectPositions.TryGetValue(me.Character, out string? position) ? position : null;
    }

    /// <summary>Клетки холла, занятые чужими фишками (кроме указанного игрока и выбывших).</summary>
    private HashSet<string> BlockedCells(string? exceptPlayerId = null)
    {
        var blocked = new HashSet<string>();
        string? except = exceptPlayerId ?? _myId;

        foreach (PlayerInfo p in _players)
        {
            if (p.Id == except || p.IsEliminated) continue;
            if (_suspectPositions.TryGetValue(p.Character, out string? position) && !Board.IsRoom(position))
            {
                blocked.Add(position);
            }
        }

        return blocked;
    }
}
