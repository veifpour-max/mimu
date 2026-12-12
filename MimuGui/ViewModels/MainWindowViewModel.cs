using System;
using System.Threading.Tasks;
using LocalMimu.Models;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;
using MimuGui.Design;
using System.Globalization;
using Avalonia.Platform.Storage;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;

namespace MimuGui.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly SessionManager _sessionManager = new SessionManager();
    private readonly LocalMessagesRepository _localMessages = new();
    private CryptoEngine? _crypto;
    public IStorageService? StorageService { get; set; }
    public CryptoVaultForKeys _vault { get; set; } = new();


    public MainWindowViewModel()
    {
        StatusMessage = "Готов ко входу";
        IsLoginVisible = true;
        IsRegisterVisible = false;
        IsMainVisible = false;
        ServerIp = _config.ServerIp;
        ServerPort = _config.ServerPort.ToString();
        _net.OnMessageReceived += HandleIncomingMessage;
        _net.OnStateChanged += (state) => StatingConnection(state);
        _net.OnMessageStatusChanged += HandleStatusChanged;
        _net.OnGroupKeyReceived += HandleIncomingGroupKey;
        _net.OnGroupMessageReceived += HandleGroupMessage;

        ChatMessages.CollectionChanged += (s, e) => RebuildChatItems();
        Groups.CollectionChanged += (s, e) => RebuildSidebarItems();
        ActiveChats.CollectionChanged += (s, e) => RebuildSidebarItems();
        RebuildSidebarItems();

        _ = InitilizeAppAsync();
    }
    private async Task InitilizeAppAsync()
    {
        try
        {
            await _localMessages.InitializeLocalDatabase();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка БД: {ex.Message}";
            IsLoginVisible = true;
            return;
        }

        var savedSession = _sessionManager.LoadSession();

        if (savedSession != null)
        {
            await AutoLoginAsync(savedSession);
        }
        else
        {
            try
            {
                StatusMessage = "Подключение к серверу..";
                await _net.ConnectAsync(_config.ServerIp, _config.ServerPort);
                StatusMessage = "Готов ко входу";
                IsLoginVisible = true;
                IsRegisterVisible = false;
            }
            catch (Exception ex)
            {
                StatusMessage = $"Ошибка подключения к серверу: {ex.Message}";
                IsLoginVisible = true;
                IsRegisterVisible = false;
                throw;
            }
        }
    }


    public async Task DownloadFileAsync(Message msg, Action<double>? onProgress = null, Action<string?>? onDone = null)
    {
        Console.WriteLine("[DEBUG-1] Вход в метод DownloadFileAsync");
        try
        {
            Dispatcher.UIThread.Post(() => StatusMessage = "Запрашиваю ссылку");
            Console.WriteLine("[DEBUG-2] Отправка RequestDownloadUrl");
            var askForUrl = new NetworkPacket(PacketType.RequestDownloadUrl, msg.FileKey);

            string url = await _net.SendAndWaitAsync(askForUrl);
            Console.WriteLine("[DEBUG-3] Получен ответ от сервера");

            if (url.StartsWith("\"") && url.EndsWith("\""))
            {
                url = url.Substring(1, url.Length - 2);
            }
            url = url.Replace("\\u0026", "&");

            Console.WriteLine($"Итоговый url: {url}");

            if (url.StartsWith("http"))
            {
                Dispatcher.UIThread.Post(() => StatusMessage = "Качаю файл из MinIO...");
                using var http = new HttpClient();
                Console.WriteLine("[DEBUG-4] Вызываю http.GetAsync...");
                var answer = await http.GetAsync(url);

                if (!answer.IsSuccessStatusCode)
                {
                    var error = await answer.Content.ReadAsStringAsync();
                    Dispatcher.UIThread.Post(() => StatusMessage = $"Ошибка скачивания: {answer.StatusCode}");
                    Console.WriteLine($"[MinIO]: {error}");
                    onDone?.Invoke(null);
                    return;
                }
                Console.WriteLine("[DEBUG-6] Читаю байты...");
                long total = answer.Content.Headers.ContentLength ?? -1;
                var buffer = new byte[81920];
                using var stream = await answer.Content.ReadAsStreamAsync();
                using var memory = new MemoryStream();
                int read;
                while ((read = await stream.ReadAsync(buffer)) > 0)
                {
                    await memory.WriteAsync(buffer.AsMemory(0, read));
                    if (total > 0)
                    {
                        onProgress?.Invoke((double)memory.Length / total);
                    }
                }
                var encryptedBytes = memory.ToArray();
                Dispatcher.UIThread.Post(() => StatusMessage = "Расшифровываю");
                Console.WriteLine($"[DEBUG-7] Скачано {encryptedBytes.Length} байт. Десериализация...");

                var jsonPayload = System.Text.Encoding.UTF8.GetString(encryptedBytes);
                var encryptedPayload = Deser.DeserJson<EncryptedPayload>(jsonPayload);

                Console.WriteLine("[DEBUG-8] Десериализация успешна. Поиск собеседника по ID...");
                Guid targetId = (msg.SenderID == _myId) ? msg.ReceiverID : msg.SenderID;
                var chatUser = ActiveChats.FirstOrDefault(u => u.Id == targetId);

                if (chatUser != null && string.IsNullOrEmpty(chatUser?.PublicKey))
                {
                    Console.WriteLine("[DEBUG-8.5] Ключа нет! Запрашиваю у сервера...");
                    await FetchPublicKeyAsync(chatUser);
                }
                if (encryptedPayload != null && _crypto != null && chatUser != null && !string.IsNullOrEmpty(chatUser.PublicKey))
                {
                    Console.WriteLine("[DEBUG-9] Ключи есть. Расшифровка...");
                    byte[] sharedSecret = _crypto.GetSharedSecret(chatUser.PublicKey);
                    byte[] decryptedBytes = _crypto.DecryptBytesToBytes(encryptedPayload, sharedSecret);

                    Console.WriteLine("[DEBUG-10] Расшифровано. Пишу на диск...");
                    string downloadsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                    string finalPath = Path.Combine(downloadsPath, msg.DisplayText);

                    await File.WriteAllBytesAsync(finalPath, decryptedBytes);
                    Console.WriteLine($"[DEBUG-11] ГОТОВО! Файл сохранен: {finalPath}");
                    Dispatcher.UIThread.Post(() => StatusMessage = $"Успех! Файл в Загрузках");
                    onDone?.Invoke(finalPath);
                }
                else
                {
                    Console.WriteLine($"[DEBUG-ERROR] payload={encryptedPayload != null}, _crypto={_crypto != null}, chatUser={chatUser != null}");
                    Dispatcher.UIThread.Post(() => StatusMessage = "Сбой расшифровки!");
                }
            }
            else
            {
                Dispatcher.UIThread.Post(() => StatusMessage = "Сервер прислал кривую ссылку!");
                onDone?.Invoke(null);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[DOWNLOAD CRASH]: {ex}");
            Dispatcher.UIThread.Post(() => StatusMessage = $"Критический сбой: {ex.Message}");
            onDone?.Invoke(null);
        }
    }

    public async Task OnAttachClick()
    {
        if (SelectedGroup != null)
        {
            StatusMessage = "Файлы в группах пока не поддерживаются";
            return;
        }
        if (IsUploading)
        {
            return;
        }
        IsUploading = true;
        try
        {
            StatusMessage = "Открытие файлов...";

            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var mainWindow = desktop.MainWindow;
                if (mainWindow == null)
                {
                    StatusMessage = "Ошибка: Окно не найдено.";
                    return;
                }
                var storage = mainWindow.StorageProvider;
                var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Выберите файл для отправки",
                    AllowMultiple = false
                });
                if (files != null && files.Count >= 1)
                {
                    var filePath = files[0].TryGetLocalPath();
                    StatusMessage = $"Выбран файл: {filePath}";

                    if (_crypto == null)
                    {
                        StatusMessage = "Сбой крипто-движка";
                        return;
                    }
                    try
                    {
                        StatusMessage = "1 условие пройдено";
                        if (SelectedUser == null)
                        {
                            StatusMessage = "Собеседник не выбран!";
                            return;
                        }
                        await FetchPublicKeyAsync(SelectedUser);
                        if (string.IsNullOrWhiteSpace(SelectedUser.PublicKey))
                        {
                            StatusMessage = "У собеседника нет ключа!";
                            return;
                        }
                        StatusMessage = "2 условие пройдено";

                        if (_crypto != null)
                        {
                            var sharedSecret = _crypto.GetSharedSecret(SelectedUser.PublicKey);

                            FileInfo fi = new FileInfo(filePath);
                            if (fi.Length > 5242880)
                            {
                                StatusMessage = "Твой файл слишком большой!";
                                return;
                            }
                            var filename = Guid.NewGuid().ToString() + ".enc";
                            var networkPacket = new NetworkPacket(PacketType.RequestUploadUrl, filename);
                            StatusMessage = "Попытка связаться с сервером";
                            StatusMessage = "Запрос ссылки у сервера...";

                            StatusMessage = $"Отправил пакет. Жду ответ...";
                            var response = await _net.SendAndWaitAsync(networkPacket);
                            StatusMessage = $"Получен ответ: {response?.Length ?? 0} символов";

                            if (string.IsNullOrEmpty(response))
                            {
                                StatusMessage = "Сервер промолчал!";
                                return;
                            }

                            if (response == null || !response.StartsWith("http") || string.IsNullOrEmpty(response))
                            {
                                StatusMessage = "Сервер не дал ссылку на загрузку";
                                return;
                            }

                            string url = response;
                            StatusMessage = "Ссылка получена! Шифрую файл...";

                            byte[] bytesOfFile = File.ReadAllBytes(filePath);
                            var encryptedPayload = _crypto.EncryptBytes(bytesOfFile, sharedSecret);
                            var seringIntoJson = Deser.SerJson(encryptedPayload);

                            byte[] contentBytes = System.Text.Encoding.UTF8.GetBytes(seringIntoJson);
                            using ByteArrayContent content = new ByteArrayContent(contentBytes);

                            StatusMessage = "Загрузка файла в MinIO...";
                            using var http = new HttpClient();
                            http.DefaultRequestHeaders.ExpectContinue = false;

                            var request = new HttpRequestMessage(HttpMethod.Put, url);
                            request.Content = new ByteArrayContent(contentBytes);
                            request.Content.Headers.ContentType = null;

                            var responseHttp = await http.SendAsync(request);

                            if (responseHttp.IsSuccessStatusCode)
                            {
                                var originalFileName = Path.GetFileName(filePath);
                                StatusMessage = "Файл успешно отправлен!";
                                var fileMeta = string.Join("|", filename, originalFileName);
                                var msg = new Message(filename, _myId, SelectedUser.Id, MessageType.File);
                                var originalText = fileMeta;

                                if (_crypto != null)
                                {
                                    msg.Text = Deser.SerJson(_crypto.Encrypt(originalText, sharedSecret));
                                }
                                await _localMessages.SaveMessagesAsync(CreateLocalMessageCopy(msg, originalText));
                                var serMsg = Deser.SerJson(msg);
                                var packet = new NetworkPacket(PacketType.ChatMessage, serMsg);
                                var displayMsg = new Message(originalText, _myId, SelectedUser.Id, MessageType.File);
                                await _net.SendPacket(packet);
                                Dispatcher.UIThread.Post(() =>
                                {
                                    ChatMessages.Add(displayMsg);
                                    NewMessageText = "";
                                });

                            }
                            else
                            {
                                StatusMessage = $"Ошибка HTTP: {responseHttp.StatusCode}";
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        StatusMessage = $"{ex.Message}";
                    }


                }
                else
                {
                    StatusMessage = "Файл не выбран.";
                }
            }
            else
            {
                StatusMessage = "Ошибка: Неверный тип приложения.";
            }

        }
        finally
        {
            IsUploading = false;
        }
    }



    private async void HandleStatusChanged(Guid msgId, MessageStatus newStatus)
    {

        await _localMessages.UpdateMessageStatusAsync(msgId.ToString(), newStatus);
        var chatId = _lastOwnMsgIds.FirstOrDefault(k => k.Value == msgId).Key;
        if (chatId != Guid.Empty && _lastMessageInfo.TryGetValue(chatId, out var lastInfo))
        {
            lastInfo.Status = newStatus;
            Dispatcher.UIThread.Post(() =>
            {
                var previewUser = ActiveChats.FirstOrDefault(u => u.Id == chatId);
                if (previewUser != null)
                {
                    previewUser.LastMessageText = previewUser.LastMessageText;
                }
            });
        }
        Dispatcher.UIThread.Post(() =>
        {
            var msg = ChatMessages.FirstOrDefault(m => m.Id == msgId);
            if (msg != null)
            {
                int index = ChatMessages.IndexOf(msg);
                msg.Status = newStatus;
                ChatMessages[index] = msg;
            }
            else
            {
                StatusMessage = "Сообщение не найдено";
            }
        });
    }

    private async Task AutoLoginAsync(SessionModel session)
    {
        _myId = session.Id;
        MyUsername = session.Username;
        StatusMessage = $"Оффлайн режим, {session.Username}";
        IsLoginVisible = false;

        var localUsers = await _localMessages.GetLocalUsersAsync();
        ActiveChats.Clear();
        foreach (var u in localUsers)
        {
            ActiveChats.Add(u);
        }

        await _net.ConnectAsync(_config.ServerIp, _config.ServerPort);

        var loginPayload = new LoginPayload(session.Username, session.PasswordHash);
        var user = await _net.AuthenticateAsync(loginPayload);

        if (user != null)
        {
            _myId = user.Id;
            _net.StartListening();
            AttachCallService();

            var privateKey = _sessionManager.LoadPrivateKey();
            if (privateKey != null)
            {
                _crypto = new CryptoEngine();
                try
                {
                    _crypto.LoadMyPrivateKey(privateKey);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(privateKey);
                }
            }
            else throw new Exception("Критическая ошибка! Приватный ключ не найден.");

            await EnsurePublicKeyUploadedAsync();

            var result = await _net.SendAndWaitAsync(new NetworkPacket(PacketType.GetChats, _myId.ToString()));
            var chats = Deser.DeserJson<List<User>>(result);
            if (chats != null)
            {
                foreach (var c in chats)
                {
                    if (!ActiveChats.Any(u => u.Id == c.Id))
                    {
                        ActiveChats.Add(c);
                    }
                }
            }

            await LoadMyGroups();

            StatusMessage = $"Добро пожаловать обратно, {user.Username}";
            IsLoginVisible = false;
            IsRegisterVisible = false;
            IsMainVisible = true;
        }
        else
        {
            _sessionManager.DeleteSession();
            throw new Exception("Не удалось авторизоваться (user == null)");
        }
    }


    private const string UndecryptableMessageText = "Не удалось расшифровать сообщение";

    private readonly NetworkService _net = new NetworkService();
    private CallService? _callService;
    public CallViewModel Call { get; } = new();
    public string Greeting { get; } = "LocalMimu v0.1";
    private readonly AppConfig _config = ConfigLoader.Load();
    public Brush MessagesBrush;

    private string _regName;
    private string _regUsername;
    private string _regPassword;
    private string _username = "";
    private string _password = "";
    private string _draftSearch = "";
    public readonly Guid InstanceId = Guid.NewGuid();
    public ObservableCollection<User> DraftedMembers { get; set; } = new();
    private string _newGroupName = "";
    public string NewGroupName
    {
        get => _newGroupName;
        set => SetProperty(ref _newGroupName, value);
    }
    private bool _isChannel = false;
    public bool IsChannel
    {
        get => _isChannel;
        set => SetProperty(ref _isChannel, value);
    }
    public string DraftSearchText
    {
        get => _draftSearch;
        set
        {
            SetProperty(ref _draftSearch, value);
        }
    }
    private bool _isReconnecting = false;
    private bool _isMainVisible = false;
    private Guid _myId;
    private User? _selectedUser;
    public string _StatusMessage = "";
    private bool _isLoginVisible = true;
    private bool _isRegisterVisible = false;
    public bool isSearchVisible = false;
    private string _search;
    public bool _isGroupVisible;
    private string _serverIp = "";
    private string _serverPort = "";
    private bool _isServerConfigMenuVisible = false;
    private bool _isUploading;
    private string _newMessageText;
    private IBrush indicator = Palette.Gray;
    private string? indicatorText = "Ожидание...";

    public ObservableCollection<User> SearchResult { get; set; } = new();
    public ObservableCollection<User> ActiveChats { get; set; } = new ObservableCollection<User>();
    public ObservableCollection<GroupChat> Groups { get; } = new();
    public ObservableCollection<Message> ChatMessages { get; } = new ObservableCollection<Message>();
    public string Username
    {
        get => _username;
        set => SetProperty(ref _username, value);
    }

    public bool IsUploading
    {
        get => _isUploading;
        set => SetProperty(ref _isUploading, value);
    }
    public bool IsServerConfigMenuVisible
    {
        get => _isServerConfigMenuVisible;
        set => SetProperty(ref _isServerConfigMenuVisible, value);
    }
    public string ServerIp
    {
        get => _serverIp;
        set => SetProperty(ref _serverIp, value);
    }
    public string ServerPort
    {
        get => _serverPort;
        set => SetProperty(ref _serverPort, value);
    }

    public bool ForceTurnRelay
    {
        get => _config.ForceTurnRelay;
        set
        {
            if (_config.ForceTurnRelay == value) return;
            _config.ForceTurnRelay = value;
            OnPropertyChanged();
            ConfigLoader.Save(_config);
            if (_callService != null)
            {
                _callService.ForceTurnRelay = value;
            }
            StatusMessage = value
                ? "Следующий звонок пойдёт только через TURN"
                : "Следующий звонок будет использовать прямое соединение";
        }
    }

    public Guid MyId => _myId;

    private string _myUsername = "Вы";
    public string MyUsername
    {
        get => _myUsername;
        set => SetProperty(ref _myUsername, value);
    }

    public bool IsGroupSelected => SelectedGroup != null;
    public string Password
    {
        get => _password;
        set => SetProperty(ref _password, value);
    }
    public string RegName
    {
        get => _regName;
        set => SetProperty(ref _regName, value);
    }
    public string RegPassword
    {
        get => _regPassword;
        set => SetProperty(ref _regPassword, value);
    }
    public string RegUsername
    {
        get => _regUsername;
        set => SetProperty(ref _regUsername, value);
    }

    public bool IsRegisterVisible
    {
        get => _isRegisterVisible;
        set => SetProperty(ref _isRegisterVisible, value);
    }
    public bool IsMainVisible
    {
        get => _isMainVisible;
        set => SetProperty(ref _isMainVisible, value);
    }
    public bool IsSearchVisible
    {
        get => isSearchVisible;
        set => SetProperty(ref isSearchVisible, value);
    }
    public bool IsGroupMenuVisible
    {
        get => _isGroupVisible;
        set => SetProperty(ref _isGroupVisible, value);
    }
    public string StatusMessage
    {
        get => _StatusMessage;
        set => SetProperty(ref _StatusMessage, value);
    }
    public bool IsLoginVisible
    {
        get => _isLoginVisible;
        set => SetProperty(ref _isLoginVisible, value);
    }

    public string SearchingText
    {
        get => _search;
        set => SetProperty(ref _search, value);
    }

    public Brush MessageColor
    {
        get => MessagesBrush;
        set => SetProperty(ref MessagesBrush, value);
    }

    public IBrush IndicatorColor
    {
        get => indicator;
        set => SetProperty(ref indicator, value);
    }
    public string? IndicatorText
    {
        get => indicatorText;
        set => SetProperty(ref indicatorText, value);
    }

    public User? SelectedUser
    {
        get => _selectedUser;
        set
        {
            if (SetProperty(ref _selectedUser, value) && value != null)
            {
                if (_selectedGroup != null)
                {
                    _selectedGroup = null;
                    OnPropertyChanged(nameof(SelectedGroup));
                }
                value.UnreadCount = 0;
                _ = _localMessages.SaveUserAsync(value);
                if (string.IsNullOrEmpty(value.PublicKey))
                {
                    _ = PrepareChatAsync(value);
                }
                else
                {
                    _ = LoadChatHistory(value.Id);
                }
                CancelSearch();
            }
            OnPropertyChanged(nameof(CurrentChatTitle));
            OnPropertyChanged(nameof(CurrentChatSubtitle));
            OnPropertyChanged(nameof(IsChatOpen));
            OnPropertyChanged(nameof(IsGroupSelected));
            OnPropertyChanged(nameof(IsDirectChatOpen));
            OnPropertyChanged(nameof(SelectedChat));
        }
    }

    private GroupChat? _selectedGroup;
    public GroupChat? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (SetProperty(ref _selectedGroup, value))
            {
                if (value != null)
                {
                    if (_selectedUser != null)
                    {
                        _selectedUser = null;
                        OnPropertyChanged(nameof(SelectedUser));
                    }
                    ChatMessages.Clear();
                    StatusMessage = $"Группа: {value.Name}";
                    _ = LoadGroupHistory(value.Id);
                }
                OnPropertyChanged(nameof(CurrentChatTitle));
                OnPropertyChanged(nameof(CurrentChatSubtitle));
                OnPropertyChanged(nameof(IsChatOpen));
                OnPropertyChanged(nameof(IsGroupSelected));
                OnPropertyChanged(nameof(IsDirectChatOpen));
                OnPropertyChanged(nameof(SelectedChat));
            }
        }
    }

    public string CurrentChatTitle => SelectedGroup?.Name ?? SelectedUser?.Username ?? "";
    public string CurrentChatSubtitle => SelectedGroup != null ? "группа" : "";
    public bool IsChatOpen => SelectedUser != null || SelectedGroup != null;
    public bool IsDirectChatOpen => SelectedUser != null && SelectedGroup == null;

    public ObservableCollection<object> ChatItems { get; } = new();
    public ObservableCollection<object> SidebarItems { get; } = new();

    public object? SelectedChat
    {
        get
        {
            if (SelectedGroup != null) return SelectedGroup;
            return SelectedUser;
        }
        set
        {
            if (value is GroupChat group)
            {
                SelectedGroup = group;
                return;
            }
            if (value is User user)
            {
                SelectedUser = user;
                return;
            }
            SelectedGroup = null;
            SelectedUser = null;
        }
    }

    private void RebuildSidebarItems()
    {
        Dispatcher.UIThread.Post(() =>
        {
            SidebarItems.Clear();
            foreach (var group in Groups)
            {
                SidebarItems.Add(group);
            }
            foreach (var chat in ActiveChats)
            {
                SidebarItems.Add(chat);
            }
        });
    }

    public async Task LoadMyGroups()
    {
        try
        {
            var packet = new NetworkPacket(PacketType.GetMyGroups, _myId.ToString());
            var answer = await _net.SendAndWaitAsync(packet);
            var myGroups = Deser.DeserJson<List<GroupChat>>(answer);
            if (myGroups == null)
            {
                return;
            }
            foreach (var group in myGroups)
            {
                var placeholder = Groups.FirstOrDefault(g => g.Id == group.Id);
                if (placeholder != null)
                {
                    Groups.Remove(placeholder);
                }
                Groups.Add(group);
                foreach (var memberId in group.Members)
                {
                    RememberGroupMember(group.Id, memberId);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GROUP] Не удалось загрузить группы: {ex.Message}");
        }
    }

    private void RebuildChatItems()
    {
        ChatItems.Clear();
        DateTime? lastDay = null;
        foreach (var msg in ChatMessages)
        {
            var day = msg.SentAt.Date;
            if (lastDay == null || day != lastDay)
            {
                ChatItems.Add(new DaySeparator(DayLabel(day)));
                lastDay = day;
            }
            ChatItems.Add(msg);
        }
    }

    private static string DayLabel(DateTime day)
    {
        if (day == DateTime.Now.Date) return "Сегодня";
        if (day == DateTime.Now.Date.AddDays(-1)) return "Вчера";
        return day.ToString("d MMMM", new CultureInfo("ru-RU"));
    }
    public string NewMessageText
    {
        get => _newMessageText;
        set => SetProperty(ref _newMessageText, value);
    }

    public void ToggleGroupMenu()
    {
        IsGroupMenuVisible = !IsGroupMenuVisible;
    }

    public async Task AddUserToDraftAsync()
    {
        if (shTools.check(DraftSearchText))
        {
            var packet = new NetworkPacket(PacketType.SearchUser, DraftSearchText);

            FlaggingSearch();
            var result = await _net.SendAndWaitAsync(packet);

            var desering = Deser.DeserJson<User>(result);

            if (desering != null)
            {
                if (DraftedMembers.Any(u => u.Id == desering.Id))
                {
                    StatusMessage = "Уже в списке";
                }
                else
                {
                    DraftedMembers.Add(desering);
                }
            }
            else if (desering == null)
            {
                StatusMessage = "Такого пользователя не существует";
            }
        }
    }
    public async Task CreateGroupCommand()
    {
        if (string.IsNullOrWhiteSpace(NewGroupName) || DraftedMembers.Count == 0)
        {
            return;
        }
        List<Guid> memberIds = DraftedMembers.Select(u => u.Id).ToList();
        await CreateGroupReq(NewGroupName, memberIds);
        NewGroupName = "";
        DraftedMembers.Clear();
        IsGroupMenuVisible = false;
    }

    private async Task ReconnectLoopAsync()
    {
        Console.WriteLine("Запуск реконнекта...");
        if (_isReconnecting)
        {
            Console.WriteLine("Уже реконнектимся");
            return;
        }
        Console.WriteLine("Цикл 1 пройден");

        _isReconnecting = true;
        int delay = 1000;
        Console.WriteLine("Bool пройден");

        while (_isReconnecting)
        {
            Console.WriteLine("Вошли в цикл");
            Dispatcher.UIThread.Post(() => IndicatorColor = Palette.Yellow);
            Console.WriteLine("перекрасили");

            try
            {
                var session = _sessionManager.LoadSession();
                Console.WriteLine($"Выгружена сессия: {session.Username}");
                if (session == null) break;
                Console.WriteLine($"Сессия != null");
                await AutoLoginAsync(session);
                Console.WriteLine($"Запускаем автоконнект");
                _isReconnecting = false;
                Console.WriteLine($"Успешно!");
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Вошли в катч");
                Console.WriteLine($"Ошибка реконнекта: {ex.Message}");
                delay *= 2;
                if (delay > 30000) delay = 30000;

                Dispatcher.UIThread.Post(() => IndicatorText = $"Повтор через {delay / 1000} сек...");

                await Task.Delay(delay);
            }
        }
    }

    private void StatingConnection(ConnectionStates? states)
    {
        if (states == ConnectionStates.Connected)
        {
            Dispatcher.UIThread.Post(() =>
            {
                IndicatorText = "Подключено";
                IndicatorColor = Palette.Green;
            });
        }
        if (states == ConnectionStates.Connecting)
        {
            Dispatcher.UIThread.Post(() =>
            {
                IndicatorText = "Соединение";
                IndicatorColor = Palette.Yellow;
            });
        }
        if (states == ConnectionStates.Disconnected)
        {
            Dispatcher.UIThread.Post(() =>
            {
                IndicatorText = "Нет сети";
                IndicatorColor = Palette.Gray;
                DetachCallService();
            });
            if (!_isReconnecting)
            {
                _ = ReconnectLoopAsync();
            }
        }
    }

    private void AttachCallService()
    {
        Dispatcher.UIThread.Post(() =>
        {
            DetachCallService();
            _callService = new CallService(_net, _myId, _config.ForceTurnRelay);
            Call.Attach(_callService, ResolvePeerName);
        });
    }

    private void DetachCallService()
    {
        Call.Detach();
        _callService?.Detach();
        _callService = null;
    }

    private string ResolvePeerName(Guid userId)
    {
        var user = ActiveChats.FirstOrDefault(u => u.Id == userId);
        if (user == null) return "Неизвестный";
        return string.IsNullOrWhiteSpace(user.Name) ? user.Username : user.Name;
    }

    public void StartCallWithSelectedUser()
    {
        if (SelectedUser == null || SelectedGroup != null) return;
        _ = Call.StartCallAsync(SelectedUser);
    }

    public void ReconnectNow()
    {
        _isReconnecting = false;
        IndicatorColor = Palette.Yellow;
        IndicatorText = "Соединение";
        _ = ReconnectLoopAsync();
    }

    public void SwitchToRegister()
    {
        StatusMessage = "";
        IsRegisterVisible = true;
        IsLoginVisible = false;
        IsMainVisible = false;
    }
    public void SwitchToLogin()
    {
        StatusMessage = "";
        IsLoginVisible = true;
        IsRegisterVisible = false;
        IsMainVisible = false;
    }
    public void ResetAfterRegisterOrLogin()
    {
        IsLoginVisible = false;
        IsRegisterVisible = false;
        IsMainVisible = true;
    }
    private async Task ProcessIncomingMessageAsync(Message msg)
    {
        var user = ActiveChats.FirstOrDefault(i => i.Id == msg.SenderID);
        if (user == null)
        {
            user = new User("Unknown", msg.SenderUsername) { Id = msg.SenderID };
            ActiveChats.Add(user);
        } 

        if (string.IsNullOrEmpty(user.PublicKey))
            await FetchPublicKeyAsync(user);

        var decryptedText = TryDecryptMessageText(msg, null, user.PublicKey);
        if (decryptedText != null)
        {
            msg.Text = decryptedText;
        }
        else if (Deser.DeserJson<EncryptedPayload>(msg.Text ?? string.Empty) != null)
        {
            msg.Text = UndecryptableMessageText;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (SelectedUser != null && msg.SenderID == SelectedUser.Id)
                ChatMessages.Add(msg);
            else
                StatusMessage = $"Новое сообщение от {msg.SenderUsername}";
            user.LastMessageText = msg.Text;
            _lastMessageInfo[msg.SenderID] = new LastMessageInfo { Time = DateTime.Now, Status = MessageStatus.Delivered, IsOwn = false };
            _lastOwnMsgIds.Remove(msg.SenderID);
            if (SelectedUser == null || SelectedUser.Id != msg.SenderID)
            {
                user.UnreadCount++;
                _ = _localMessages.SaveUserAsync(user);
            }
        });
    }
    private void HandleIncomingMessage(Message msg)
    {
        _ = ProcessIncomingMessageAsync(msg);
    }

    public void FlaggingSearch()
    {
        SearchResult.Clear();
        IsSearchVisible = true;
    }
    public void CancelSearch()
    {
        SearchingText = "";
        IsSearchVisible = false;
    }
    public async Task LoadChatHistory(Guid targetId)
    {
        try
        {
            string? peerPublicKey = SelectedUser?.PublicKey;
            var localById = new Dictionary<Guid, Message>();
            if (_myId != Guid.Empty)
            {
                StatusMessage = $"Загрузка чата с @{SelectedUser?.Username}...";

                var resultFromLoading = await _localMessages.GetChatHistoryAsync(_myId, targetId);
                localById = resultFromLoading.ToDictionary(m => m.Id);
                if (_crypto == null || string.IsNullOrWhiteSpace(peerPublicKey))
                {
                    StatusMessage = "Публичный ключ собеседника не найден!";
                }

                Dispatcher.UIThread.Post(() =>
                {
                    ChatMessages.Clear();
                    foreach (var c in resultFromLoading)
                    {
                        var decrypted = TryDecryptMessageText(c, null, peerPublicKey);
                        if (decrypted != null)
                        {
                            c.Text = decrypted;
                        }
                        else if (Deser.DeserJson<EncryptedPayload>(c.Text ?? string.Empty) != null)
                        {
                            c.Text = UndecryptableMessageText;
                        }
                        ChatMessages.Add(c);
                    }
                });
            }
            var joinedStr = string.Join("|", _myId, targetId);
            var packet = new NetworkPacket(PacketType.GetChatsHistory, joinedStr);

            var result = await _net.SendAndWaitAsync(packet);
            var history = Deser.DeserJson<List<Message>>(result);

            if (history != null)
            {
                foreach (var msg in history)
                {
                    await _localMessages.SaveMessagesAsync(msg);
                }
                Dispatcher.UIThread.Post(() =>
                {
                    ChatMessages.Clear();
                    foreach (var msg in history)
                    {
                        localById.TryGetValue(msg.Id, out var localCopy);
                        var decrypted = TryDecryptMessageText(msg, localCopy, peerPublicKey);
                        if (decrypted != null)
                        {
                            msg.Text = decrypted;
                        }
                        else if (Deser.DeserJson<EncryptedPayload>(msg.Text ?? string.Empty) != null)
                        {
                            msg.Text = UndecryptableMessageText;
                        }
                        ChatMessages.Add(msg);
                    }
                });

                StatusMessage = $"Чат с @{SelectedUser?.Username}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка загрузки истории: {ex.Message}";
        }
    }


    public async Task SearchingUserAsync()
    {
        if (shTools.check(SearchingText))
        {
            var packet = new NetworkPacket(PacketType.SearchUser, SearchingText);

            FlaggingSearch();
            var result = await _net.SendAndWaitAsync(packet);

            var desering = Deser.DeserJson<User>(result);

            if (desering != null)
            {
                SearchResult.Add(desering);
            }
            else if (desering == null)
            {
                var dummy = new User("Такого польователя не существует", "Никого нет");
                SearchResult.Add(dummy);
                StatusMessage = "Пользователь не найден";
            }

        }
    }

    public async Task CreateGroupReq(string GroupName, List<Guid> members)
    {
        var createReq = new CreateGroupPayload() { GroupName = GroupName, MemberIds = members, IsGroup = true };
        var seringReq = Deser.SerJson(createReq);
        var networkPacket = new NetworkPacket(PacketType.CreateGroup, seringReq);
        var answer = await _net.SendAndWaitAsync(networkPacket);
        var deseringAnswer = Deser.DeserJson<GroupChat>(answer);
        if (deseringAnswer == null)
        {
            StatusMessage = "Сервер не смог создать группу";
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            Groups.Add(deseringAnswer);
            SelectedGroup = deseringAnswer;
        });
        foreach (var memberId in deseringAnswer.Members)
        {
            RememberGroupMember(deseringAnswer.Id, memberId);
        }
        await DistributeMyGroupKey(deseringAnswer.Id, deseringAnswer.Members);
    }

    private readonly Dictionary<Guid, byte[]> _myGroupKeys = new();
    private readonly Dictionary<Guid, HashSet<Guid>> _groupKeySentTo = new();
    private readonly Dictionary<Guid, HashSet<Guid>> _knownGroupMembers = new();
    private readonly Dictionary<Guid, LastMessageInfo> _lastMessageInfo = new();
    private readonly Dictionary<Guid, Guid> _lastOwnMsgIds = new();

    public LastMessageInfo? GetLastMessageInfo(Guid userId)
    {
        return _lastMessageInfo.TryGetValue(userId, out var info) ? info : null;
    }

    private byte[] EnsureMyGroupKey(Guid groupId)
    {
        if (!_myGroupKeys.TryGetValue(groupId, out var key))
        {
            key = _crypto!.GenerateSenderKeys();
            _myGroupKeys[groupId] = key;
            _vault.KeyWrite(groupId, _myId, key);
        }
        return key;
    }

    private void RememberGroupMember(Guid groupId, Guid memberId)
    {
        if (!_knownGroupMembers.TryGetValue(groupId, out var set))
        {
            set = new HashSet<Guid>();
            _knownGroupMembers[groupId] = set;
        }
        set.Add(memberId);
    }
    private async Task DistributeMyGroupKey(Guid groupId, List<Guid>? targets = null)
    {
        if (_crypto == null)
        {
            return;
        }
        byte[] mySenderKey = EnsureMyGroupKey(groupId);
        if (targets == null)
        {
            targets = _knownGroupMembers.TryGetValue(groupId, out var known) ? known.ToList() : new List<Guid>();
        }
        if (!_groupKeySentTo.TryGetValue(groupId, out var sent))
        {
            sent = new HashSet<Guid>();
            _groupKeySentTo[groupId] = sent;
        }
        foreach (var targetId in targets.Distinct())
        {
            if (targetId == _myId || sent.Contains(targetId))
            {
                continue;
            }
            var packet = new NetworkPacket(PacketType.GetPublicKey, targetId.ToString());
            var answer = await _net.SendAndWaitAsync(packet);

            var id = answer?.Split('|');
            if (id == null || id.Length < 2 || !Guid.TryParse(id[0], out var userId))
            {
                Console.WriteLine($"[GROUP] Не удалось получить ключ участника {targetId}");
                continue;
            }
            var sharedSecret = _crypto.GetSharedSecret(id[1]);
            var encMyKey = _crypto.EncryptBytes(mySenderKey, sharedSecret);
            var serEncKey = Deser.SerJson(encMyKey);

            var groupPayload = new GroupKeyPayload() { SenderId = _myId, GroupId = groupId, TargetUserId = userId, EncryptedSenderKeyBase64 = serEncKey };
            var seringPayload = Deser.SerJson(groupPayload);
            var networkPacket = new NetworkPacket(PacketType.SendingGroupKey, seringPayload);
            await _net.SendPacket(networkPacket);
            sent.Add(targetId);
        }
    }

    public async Task<GroupMessagePayload?> SendGroupMessage(string text, Guid groupId)
    {
        if (_crypto == null)
        {
            StatusMessage = "Крипто-движок не загружен!";
            return null;
        }
        await DistributeMyGroupKey(groupId);
        byte[]? myKey = _vault.KeyGet(groupId, _myId);
        if (myKey == null)
        {
            StatusMessage = "Нет ключа этой группы!";
            return null;
        }
        EncryptedPayload eP = _crypto.Encrypt(text, myKey);
        var payload = new GroupMessagePayload
        {
            MessageId = Guid.NewGuid(),
            GroupId = groupId,
            SenderId = _myId,
            EncryptedText = Deser.SerJson(eP),
            SentAt = DateTime.Now
        };
        var serPayload = Deser.SerJson(payload);
        var packet = new NetworkPacket(PacketType.GroupMessage, serPayload);
        await _net.SendPacket(packet);
        return payload;
    }
    public void ToggleServerConfigMenu()
    {
        IsServerConfigMenuVisible = !IsServerConfigMenuVisible;
        if (IsServerConfigMenuVisible)
        {
            ServerIp = _config.ServerIp;
            ServerPort = _config.ServerPort.ToString();
        }
    }

    public void ApplyServerConfig()
    {
        if (!shTools.check(ServerIp))
        {
            StatusMessage = "Адрес сервера не может быть пустым";
            return;
        }
        if (!int.TryParse(ServerPort, out var port))
        {
            StatusMessage = "Порт должен быть числом от 1 до 65535";
            return;
        }

        _config.ServerIp = ServerIp.Trim();
        _config.ServerPort = port;
        ConfigLoader.Save(_config);
        IsServerConfigMenuVisible = false;
        StatusMessage = $"Сервер: {_config.ServerIp}:{_config.ServerPort}. Вступит в силу при следующем подключении";
    }

    public async Task LoadGroupHistory(Guid groupId)
    {
        try
        {
            if (_crypto == null)
            {
                return;
            }
            var localHistory = await _localMessages.GetLocalGroupHistoryAsync(groupId);
            RenderGroupHistory(groupId, localHistory);

            try
            {
                var packet = new NetworkPacket(PacketType.GetGroupHistory, groupId.ToString());
                var answer = await _net.SendAndWaitAsync(packet);
                var serverHistory = Deser.DeserJson<List<GroupMessagePayload>>(answer);
                if (serverHistory == null)
                {
                    return;
                }
                foreach (var payload in serverHistory)
                {
                    await _localMessages.SaveLocalGroupMessageAsync(payload);
                }
                var fresh = await _localMessages.GetLocalGroupHistoryAsync(groupId);
                RenderGroupHistory(groupId, fresh);
            }
            catch (Exception Ex)
            {
                Console.WriteLine($"Серверная история недоступна: {Ex.Message}");
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка загрузки истории группы: {ex.Message}";
        }
    }

    private void RenderGroupHistory(Guid groupId, List<GroupMessagePayload> history)
    {
        if (_crypto == null)
        {
            return;
        }
        var crypto = _crypto;
        Dispatcher.UIThread.Post(() =>
        {
            ChatMessages.Clear();
            foreach (var payload in history)
            {
                byte[]? senderKey = _vault.KeyGet(groupId, payload.SenderId);
                if (senderKey == null)
                {
                    Console.WriteLine($"[GROUP] Нет ключа отправителя {payload.SenderId}, сообщение пропущено");
                    continue;
                }
                var encryptedPayload = Deser.DeserJson<EncryptedPayload>(payload.EncryptedText);
                if (encryptedPayload == null)
                {
                    continue;
                }
                try
                {
                    string plainText = crypto.Decrypt(encryptedPayload, senderKey);
                    var knownUser = ActiveChats.FirstOrDefault(u => u.Id == payload.SenderId);
                    var msg = new Message(plainText, payload.SenderId, groupId, MessageType.Text)
                    {
                        Id = payload.MessageId,
                        SentAt = payload.SentAt,
                        SenderUsername = knownUser?.Username ?? payload.SenderId.ToString("N")[..8]
                    };
                    ChatMessages.Add(msg);
                }
                catch
                {
                    StatusMessage = "Не удалось расшифровать сообщение из истории группы";
                }
            }
        });
    }

    private void EnsureGroupPlaceholder(Guid groupId)
    {
        if (Groups.Any(g => g.Id == groupId))
        {
            return;
        }
        var placeholder = new GroupChat()
        {
            Id = groupId,
            Name = $"Группа {groupId.ToString("N")[..6]}",
            OwnerId = Guid.Empty,
            Members = new List<Guid>()
        };
        Dispatcher.UIThread.Post(() =>
        {
            if (!Groups.Any(g => g.Id == groupId))
            {
                Groups.Add(placeholder);
            }
        });
    }

    private async void HandleGroupMessage(GroupMessagePayload msg)
    {
        _ = ProcessGroupMessageAsync(msg);
    }

    private async Task ProcessGroupMessageAsync(GroupMessagePayload payload)
    {
        try
        {
            if (_crypto == null)
            {
                return;
            }
            await _localMessages.SaveLocalGroupMessageAsync(payload);
            byte[]? senderKey = _vault.KeyGet(payload.GroupId, payload.SenderId);
            if (senderKey == null)
            {
                Console.WriteLine($"[GROUP] Нет ключа отправителя {payload.SenderId} для группы {payload.GroupId}");
                return;
            }
            var encryptedPayload = Deser.DeserJson<EncryptedPayload>(payload.EncryptedText);
            if (encryptedPayload == null)
            {
                return;
            }
            string plainText = _crypto.Decrypt(encryptedPayload, senderKey);

            RememberGroupMember(payload.GroupId, payload.SenderId);

            var knownUser = ActiveChats.FirstOrDefault(u => u.Id == payload.SenderId);
            string senderName = knownUser?.Username ?? payload.SenderId.ToString("N")[..8];

            EnsureGroupPlaceholder(payload.GroupId);

            var displayMsg = new Message(plainText, payload.SenderId, payload.GroupId, MessageType.Text);
            displayMsg.SenderUsername = senderName;

            Dispatcher.UIThread.Post(() =>
            {
                if (SelectedGroup != null && SelectedGroup.Id == payload.GroupId)
                {
                    ChatMessages.Add(displayMsg);
                }
                else
                {
                    StatusMessage = "Новое сообщение в группе";
                }
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка группового сообщения: {ex.Message}";
        }
    }
    private async void HandleIncomingGroupKey(GroupKeyPayload payload)
    {
        try
        {
            if (_crypto == null)
            {
                return;
            }
            var encryptedKey = Deser.DeserJson<EncryptedPayload>(payload.EncryptedSenderKeyBase64);
            if (encryptedKey == null)
            {
                return;
            }
            var packet = new NetworkPacket(PacketType.GetPublicKey, payload.SenderId.ToString());
            var answer = await _net.SendAndWaitAsync(packet);

            var parts = answer?.Split('|');
            if (parts == null || parts.Length < 2)
            {
                return;
            }
            byte[] sharedSecret = _crypto.GetSharedSecret(parts[1]);
            byte[] cleanKey = _crypto.DecryptBytesToBytes(encryptedKey, sharedSecret);
            _vault.KeyWrite(payload.GroupId, payload.SenderId, cleanKey);

            var ser = Deser.SerJson(payload);
            var packetToServer = new NetworkPacket(PacketType.AckGroupKey, ser);
            await _net.SendPacket(packetToServer);

            if (SelectedGroup?.Id == payload.GroupId)
            {
                _ = LoadGroupHistory(payload.GroupId);
            }

            RememberGroupMember(payload.GroupId, payload.SenderId);
            await DistributeMyGroupKey(payload.GroupId, new List<Guid> { payload.SenderId });

            var known = Groups.Any(g => g.Id == payload.GroupId);
            EnsureGroupPlaceholder(payload.GroupId);
            Dispatcher.UIThread.Post(() => StatusMessage = known ? "Ключ группы получен" : "Тебя добавили в группу");
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка ключа группы: {ex.Message}";
        }
    }

    public async void OnLogClicked()
    {
        if (shTools.check(Username) && shTools.check(Password))
        {
            await _net.ConnectAsync(_config.ServerIp, _config.ServerPort);
            StatusMessage = "Вход..";
            var loginPayload = new LoginPayload(Username, Password);
            var user = await _net.AuthenticateAsync(loginPayload);

            if (user != null)
            {
                _myId = user.Id;
                MyUsername = user.Username;
                var privateKey = _sessionManager.LoadPrivateKey();
                if (privateKey != null)
                {
                    _crypto = new CryptoEngine();
                    try
                    {
                        _crypto.LoadMyPrivateKey(privateKey);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(privateKey);
                    }
                }
                else
                {
                    StatusMessage = $"Критическая ошибка! Приватный ключ не найден. Чат невозможен";
                }
                await EnsurePublicKeyUploadedAsync();
                _sessionManager.SaveSession(user.Username, Password, user.Id, _config.ServerIp);
                StatusMessage = $"Добро пожаловать, {user.Username}";
                _net.StartListening();
                AttachCallService();
                IsLoginVisible = false;
                IsRegisterVisible = false;
                IsMainVisible = true;

                var result = await _net.SendAndWaitAsync(new NetworkPacket(PacketType.GetChats, _myId.ToString()));
                var chats = Deser.DeserJson<List<User>>(result);
                if (chats != null)
                {
                    ActiveChats.Clear();
                    foreach (var c in chats)
                    {
                        ActiveChats.Add(c);
                        await _localMessages.SaveUserAsync(c);
                    }
                }

                await LoadMyGroups();
            }
            if (user == null)
            {
                StatusMessage = "Неверный логин или пароль";
            }
        }
        else if (!shTools.check(Username) || !shTools.check(Password) || !shTools.check(Password) && !shTools.check(Password))
        {
            StatusMessage = "Заполните все поля!";
        }
    }
    public async Task OnSendClicked()
    {
        try
        {
            if (!shTools.check(NewMessageText))
            {
                return;
            }

            if (SelectedGroup != null)
            {
                var groupId = SelectedGroup.Id;
                var groupText = NewMessageText;
                var sentGroupMsg = await SendGroupMessage(groupText, groupId);
                if (sentGroupMsg == null)
                {
                    return;
                }
                await _localMessages.SaveLocalGroupMessageAsync(sentGroupMsg);
                var groupDisplayMsg = new Message(groupText, _myId, groupId, MessageType.Text)
                {
                    Id = sentGroupMsg.MessageId,
                    SentAt = sentGroupMsg.SentAt
                };
                Dispatcher.UIThread.Post(() =>
                {
                    ChatMessages.Add(groupDisplayMsg);
                    NewMessageText = "";
                });
                return;
            }

            if (SelectedUser == null)
            {
                return;
            }
            var checking = ActiveChats.FirstOrDefault(i => i.Id == SelectedUser.Id);
            if (checking == null)
            {
                ActiveChats.Add(SelectedUser);
            }
            await FetchPublicKeyAsync(SelectedUser);
            var msg = new Message(NewMessageText, _myId, SelectedUser.Id, MessageType.Text);
            var originalText = NewMessageText;
            if (_crypto != null && !string.IsNullOrEmpty(SelectedUser.PublicKey))
            {
                msg.Text = Deser.SerJson(EncryptForPeer(originalText, SelectedUser.PublicKey));
            }
            else
            {
                if (_crypto == null) StatusMessage = "Твой приватный ключ не загружен!";
                else
                {
                    StatusMessage = "У собеседника нет публичного ключа!";
                }
                return;
            }
            msg.Status = MessageStatus.Pending;
            await _localMessages.SaveMessagesAsync(CreateLocalMessageCopy(msg, originalText));
            var sering = Deser.SerJson(msg);
            var newPacket = new NetworkPacket(PacketType.ChatMessage, sering);
            await _net.SendPacket(newPacket);
            var chatUser = SelectedUser;
            _lastMessageInfo[chatUser.Id] = new LastMessageInfo { Time = DateTime.Now, Status = MessageStatus.Sent, IsOwn = true };
            _lastOwnMsgIds[chatUser.Id] = msg.Id;
            chatUser.LastMessageText = $"Вы: {originalText}";
            _ = _localMessages.SaveUserAsync(chatUser);
            var displayMsg = new Message(originalText, _myId, SelectedUser.Id, MessageType.Text);
            Dispatcher.UIThread.Post(() =>
            {
                ChatMessages.Add(displayMsg);
                NewMessageText = "";
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка отправки: {ex.Message}";
        }
    }
    private async Task PrepareChatAsync(User user)
    {
        if (string.IsNullOrEmpty(user.PublicKey))
        {
            await FetchPublicKeyAsync(user);
        }

        await LoadChatHistory(user.Id);
    }
    private async Task EnsurePublicKeyUploadedAsync()
    {
        if (_crypto == null || !_crypto.NeedsPublicKeyUpload)
        {
            return;
        }

        var pendingPrivateKey = _crypto.ExportMyPrivateKey();
        try
        {
            _sessionManager.SavePrivateKey(pendingPrivateKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pendingPrivateKey);
        }

        _net.StartListening();
        try
        {
            await _net.UpdatePublicKeyAsync(_crypto.GetMyPublicKeyBase64());
            _crypto.MarkPublicKeyUploaded();
            var updatedPrivateKey = _crypto.ExportMyPrivateKey();
            try
            {
                _sessionManager.SavePrivateKey(updatedPrivateKey);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(updatedPrivateKey);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось обновить публичный ключ: {ex.Message}";
        }
    }

    private EncryptedPayload EncryptForPeer(string plainText, string peerPublicKey)
    {
        byte[] sharedSecret = _crypto!.GetSharedSecret(peerPublicKey);
        try
        {
            return _crypto.Encrypt(plainText, sharedSecret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
        }
    }

    private EncryptedPayload EncryptForSelf(string plainText)
    {
        byte[] sharedSecret = _crypto!.GetSharedSecret(_crypto.GetMyPublicKeyBase64());
        try
        {
            return _crypto.Encrypt(plainText, sharedSecret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
        }
    }

    private Message CreateLocalMessageCopy(Message source, string plainText)
    {
        var copy = new Message(plainText, source.SenderID, source.ReceiverID, source.Type)
        {
            Id = source.Id,
            SentAt = source.SentAt,
            Status = source.Status
        };

        if (_crypto != null)
        {
            copy.Text = Deser.SerJson(EncryptForSelf(plainText));
        }

        return copy;
    }

    private string? TryDecryptMessageText(Message message, Message? localCopy, string? peerPublicKey)
    {
        if (_crypto == null)
        {
            return null;
        }

        var source = message.SenderID == _myId && localCopy != null ? localCopy : message;
        EncryptedPayload? payload;
        try
        {
            payload = Deser.DeserJson<EncryptedPayload>(source.Text ?? string.Empty);
        }
        catch
        {
            return null;
        }

        if (payload == null)
        {
            return ReferenceEquals(source, message) ? null : source.Text;
        }

        try
        {
            var nonce = Convert.FromBase64String(payload.NonceBase64);
            if (nonce.Length != 12)
            {
                return _crypto.Decrypt(payload, Array.Empty<byte>());
            }

            if (string.IsNullOrWhiteSpace(peerPublicKey))
            {
                return null;
            }

            byte[] sharedSecret = _crypto.GetSharedSecret(peerPublicKey);
            try
            {
                return _crypto.Decrypt(payload, sharedSecret);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(sharedSecret);
            }
        }
        catch
        {
            return null;
        }
    }

    private async Task FetchPublicKeyAsync(User user)
    {
        try
        {
            var packet = new NetworkPacket(PacketType.GetPublicKey, user.Id.ToString());
            var result = await _net.SendAndWaitAsync(packet);
            var parts = result?.Split('|');

            if (parts != null && parts.Length == 2)
            {
                user.PublicKey = parts[1];
                await _localMessages.SaveUserAsync(user);

                StatusMessage = "Ключ собеседника получен.";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка загрузки ключа: {ex.Message}";
        }
    }
    public async Task OnRegisterClick()
    {
        if (shTools.check(RegName) && shTools.check(RegUsername) && shTools.check(RegPassword))
        {
            using var crypto = new CryptoEngine();
            var publicKey = crypto.GetMyPublicKeyBase64();
            var privateKey = crypto.ExportMyPrivateKey();
            _sessionManager.SavePrivateKey(privateKey);
            var payload = new RegisterPayload(RegName, RegUsername, RegPassword, publicKey);
            try
            {
                var success = await _net.RegisterAsync(payload);
                if (success)
                {
                    StatusMessage = "Успешная регистрация, теперь войдите";
                    SwitchToLogin();
                    Username = RegUsername;
                }
                else
                {
                    _sessionManager.DeletePrivateKey();
                    StatusMessage = "Ошибка регистрации. Возможно, username занят.";
                }
            }
            catch (Exception ex)
            {
                StatusMessage = $"Ошибка регистрации: {ex.Message}";
            }


        }
    }

}
