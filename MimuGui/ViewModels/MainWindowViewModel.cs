using System;
using System.Threading.Tasks;
using System.Threading;
using LocalMimu.Models;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia.Threading;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;
using MimuGui.Design;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MimuGui.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly SessionManager _sessionManager = new SessionManager();
    private readonly LocalMessagesRepository _localMessages = new();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly object _stateLock = new();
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

        ChatMessages.CollectionChanged += OnChatMessagesChanged;
        Groups.CollectionChanged += (_, _) => ScheduleSidebarSync();
        ActiveChats.CollectionChanged += (_, _) => ScheduleSidebarSync();
        SyncSidebarItems();

        _ = InitializeAppAsync();
    }

    private static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private void SetStatus(string message)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            StatusMessage = message;
        }
        else
        {
            Dispatcher.UIThread.Post(() => StatusMessage = message);
        }
    }

    private async Task InitializeAppAsync()
    {
        try
        {
            await _localMessages.InitializeLocalDatabase();
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка БД: {ex.Message}");
            IsLoginVisible = true;
            IsRegisterVisible = false;
            IsMainVisible = false;
            return;
        }

        var savedSession = _sessionManager.LoadSession();

        if (savedSession != null)
        {
            try
            {
                await AutoLoginAsync(savedSession);
            }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    StatusMessage = $"Не удалось войти автоматически: {ex.Message}";
                    IsLoginVisible = true;
                    IsRegisterVisible = false;
                    IsMainVisible = false;
                    Username = savedSession.Username;
                });
            }
            return;
        }

        try
        {
            SetStatus("Подключение к серверу..");
            await _net.ConnectAsync(_config.ServerIp, _config.ServerPort);
            SetStatus("Готов ко входу");
            IsLoginVisible = true;
            IsRegisterVisible = false;
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка подключения к серверу: {ex.Message}");
            IsLoginVisible = true;
            IsRegisterVisible = false;
        }
    }


    public async Task DownloadFileAsync(Message msg, Action<double>? onProgress = null, Action<string?>? onDone = null)
    {
        bool finished = false;
        void Finish(string? path)
        {
            if (finished) return;
            finished = true;
            onDone?.Invoke(path);
        }

        try
        {
            SetStatus("Запрашиваю ссылку");
            var askForUrl = new NetworkPacket(PacketType.RequestDownloadUrl, msg.FileKey);
            string rawUrl = await _net.SendAndWaitAsync(askForUrl).ConfigureAwait(false);
            string url = NormalizeUrl(rawUrl);

            if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                SetStatus("Сервер прислал некорректную ссылку");
                Finish(null);
                return;
            }

            SetStatus("Скачиваю файл...");
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                SetStatus($"Ошибка скачивания: {(int)response.StatusCode}");
                Finish(null);
                return;
            }

            long total = response.Content.Headers.ContentLength ?? -1;
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var memory = total > 0 && total < int.MaxValue ? new MemoryStream((int)total) : new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                await memory.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                if (total > 0)
                {
                    onProgress?.Invoke(Math.Clamp((double)memory.Length / total, 0, 1));
                }
            }

            SetStatus("Расшифровываю");
            var encryptedPayload = Deser.DeserJson<EncryptedPayload>(Encoding.UTF8.GetString(memory.ToArray()));
            Guid targetId = msg.SenderID == _myId ? msg.ReceiverID : msg.SenderID;
            User? chatUser = await Dispatcher.UIThread.InvokeAsync(() => ActiveChats.FirstOrDefault(u => u.Id == targetId));

            if (chatUser != null && string.IsNullOrEmpty(chatUser.PublicKey))
            {
                await FetchPublicKeyAsync(chatUser).ConfigureAwait(false);
            }

            var crypto = _crypto;
            if (encryptedPayload == null || crypto == null || chatUser == null || string.IsNullOrEmpty(chatUser.PublicKey))
            {
                SetStatus("Не удалось расшифровать файл");
                Finish(null);
                return;
            }

            byte[] decryptedBytes;
            byte[] sharedSecret = crypto.GetSharedSecret(chatUser.PublicKey);
            try
            {
                decryptedBytes = crypto.DecryptBytesToBytes(encryptedPayload, sharedSecret);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(sharedSecret);
            }

            string downloadsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(downloadsPath);
            string fileName = Path.GetFileName(msg.DisplayText);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = "file.bin";
            }
            string finalPath = GetUniqueFilePath(downloadsPath, fileName);

            await File.WriteAllBytesAsync(finalPath, decryptedBytes).ConfigureAwait(false);
            SetStatus("Файл сохранён в Загрузках");
            Finish(finalPath);
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка скачивания: {ex.Message}");
            Finish(null);
        }
    }

    private static string NormalizeUrl(string? raw)
    {
        string url = (raw ?? string.Empty).Trim();
        if (url.Length >= 2 && url[0] == '"' && url[^1] == '"')
        {
            try
            {
                url = JsonSerializer.Deserialize<string>(url) ?? url[1..^1];
            }
            catch (JsonException)
            {
                url = url[1..^1];
            }
        }
        return url.Replace("\\u0026", "&", StringComparison.Ordinal).Trim();
    }

    private static string GetUniqueFilePath(string directory, string fileName)
    {
        string baseName = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);
        string candidate = Path.Combine(directory, fileName);
        int suffix = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{baseName} ({suffix}){extension}");
            suffix++;
        }
        return candidate;
    }

    public async Task OnAttachClick()
    {
        if (SelectedGroup != null)
        {
            SetStatus("Файлы в группах пока не поддерживаются");
            return;
        }
        if (IsUploading)
        {
            return;
        }
        if (SelectedUser == null)
        {
            SetStatus("Собеседник не выбран!");
            return;
        }

        var peer = SelectedUser;
        var crypto = _crypto;
        if (crypto == null)
        {
            SetStatus("Сбой крипто-движка");
            return;
        }
        if (StorageService == null)
        {
            SetStatus("Ошибка: хранилище недоступно.");
            return;
        }

        IsUploading = true;
        try
        {
            SetStatus("Выбор файла...");
            string? filePath = await StorageService.PickFileAsync();
            if (string.IsNullOrWhiteSpace(filePath))
            {
                SetStatus("Файл не выбран.");
                return;
            }
            if (!File.Exists(filePath))
            {
                SetStatus("Файл не найден.");
                return;
            }

            var fileInfo = new FileInfo(filePath);
            if (fileInfo.Length > 5242880)
            {
                SetStatus("Файл слишком большой! Максимум 5 МБ.");
                return;
            }

            if (string.IsNullOrEmpty(peer.PublicKey))
            {
                await FetchPublicKeyAsync(peer);
            }
            if (string.IsNullOrWhiteSpace(peer.PublicKey))
            {
                SetStatus("У собеседника нет ключа!");
                return;
            }

            byte[] sharedSecret = crypto.GetSharedSecret(peer.PublicKey);
            try
            {
                string remoteName = Guid.NewGuid().ToString() + ".enc";
                SetStatus("Запрос ссылки у сервера...");
                var response = await _net.SendAndWaitAsync(new NetworkPacket(PacketType.RequestUploadUrl, remoteName));
                string url = NormalizeUrl(response);
                if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    SetStatus("Сервер не дал ссылку на загрузку");
                    return;
                }

                SetStatus("Шифрую и загружаю файл...");
                string originalText = string.Join("|", remoteName, Path.GetFileName(filePath));
                EncryptedPayload encryptedPayload = crypto.EncryptBytes(File.ReadAllBytes(filePath), sharedSecret);
                byte[] contentBytes = Encoding.UTF8.GetBytes(Deser.SerJson(encryptedPayload));

                using var request = new HttpRequestMessage(HttpMethod.Put, url);
                request.Content = new ByteArrayContent(contentBytes);
                request.Content.Headers.ContentType = null;
                using var responseHttp = await Http.SendAsync(request);
                if (!responseHttp.IsSuccessStatusCode)
                {
                    SetStatus($"Ошибка загрузки: {(int)responseHttp.StatusCode}");
                    return;
                }

                var msg = new Message(remoteName, _myId, peer.Id, MessageType.File)
                {
                    Text = Deser.SerJson(crypto.Encrypt(originalText, sharedSecret))
                };
                await _localMessages.SaveMessagesAsync(CreateLocalMessageCopy(msg, originalText));
                await _net.SendPacket(new NetworkPacket(PacketType.ChatMessage, Deser.SerJson(msg)));

                var displayMsg = new Message(originalText, _myId, peer.Id, MessageType.File)
                {
                    Id = msg.Id,
                    SentAt = msg.SentAt,
                    Status = MessageStatus.Sent
                };

                OnUi(() =>
                {
                    var chatUser = ActiveChats.FirstOrDefault(u => u.Id == peer.Id) ?? peer;
                    lock (_stateLock)
                    {
                        _lastMessageInfo[chatUser.Id] = new LastMessageInfo { Time = msg.SentAt, Status = MessageStatus.Sent, IsOwn = true };
                        _lastOwnMsgIds[chatUser.Id] = msg.Id;
                    }
                    chatUser.LastMessageText = $"Вы: {displayMsg.DisplayText}";
                    _ = _localMessages.SaveUserAsync(chatUser);
                    if (SelectedUser?.Id == peer.Id)
                    {
                        ChatMessages.Add(displayMsg);
                    }
                });
                SetStatus("Файл отправлен");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(sharedSecret);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка отправки файла: {ex.Message}");
        }
        finally
        {
            IsUploading = false;
        }
    }



    private async void HandleStatusChanged(Guid msgId, MessageStatus newStatus)
    {
        try
        {
            await _localMessages.UpdateMessageStatusAsync(msgId.ToString(), newStatus);
            Guid chatId = Guid.Empty;
            lock (_stateLock)
            {
                foreach (var pair in _lastOwnMsgIds)
                {
                    if (pair.Value == msgId)
                    {
                        chatId = pair.Key;
                        break;
                    }
                }
            }

            OnUi(() =>
            {
                if (chatId != Guid.Empty)
                {
                    lock (_stateLock)
                    {
                        if (_lastMessageInfo.TryGetValue(chatId, out var lastInfo))
                        {
                            lastInfo.Status = newStatus;
                        }
                    }
                    var previewUser = ActiveChats.FirstOrDefault(u => u.Id == chatId);
                    if (previewUser != null)
                    {
                        previewUser.LastMessageText = previewUser.LastMessageText;
                    }
                }
                var msg = ChatMessages.FirstOrDefault(m => m.Id == msgId);
                if (msg != null)
                {
                    msg.Status = newStatus;
                }
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[STATUS] Не удалось обновить статус: {ex.Message}");
        }
    }

    private async Task AutoLoginAsync(SessionModel session)
    {
        OnUi(() =>
        {
            _myId = session.Id;
            MyUsername = session.Username;
            StatusMessage = $"Оффлайн режим, {session.Username}";
            IsLoginVisible = false;
            IsRegisterVisible = false;
            IsMainVisible = true;
        });

        var localUsers = await _localMessages.GetLocalUsersAsync();
        OnUi(() =>
        {
            Guid? selectedUserId = _selectedUser?.Id;
            ActiveChats.Clear();
            foreach (var u in localUsers)
            {
                ActiveChats.Add(u);
            }
            if (selectedUserId != null)
            {
                var restored = ActiveChats.FirstOrDefault(u => u.Id == selectedUserId.Value);
                if (restored != null)
                {
                    _selectedUser = restored;
                    OnPropertyChanged(nameof(SelectedUser));
                    OnPropertyChanged(nameof(SelectedChat));
                }
            }
        });

        await _net.ConnectAsync(_config.ServerIp, _config.ServerPort);

        var loginPayload = new LoginPayload(session.Username, session.PasswordHash);
        var user = await _net.AuthenticateAsync(loginPayload);

        if (user == null)
        {
            _sessionManager.DeleteSession();
            throw new Exception("Не удалось авторизоваться");
        }

        _myId = user.Id;

        var privateKey = _sessionManager.LoadPrivateKey();
        if (privateKey == null)
        {
            throw new Exception("Критическая ошибка! Приватный ключ не найден.");
        }

        var crypto = new CryptoEngine();
        try
        {
            crypto.LoadMyPrivateKey(privateKey);
        }
        catch
        {
            crypto.Dispose();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
        }

        _crypto?.Dispose();
        _crypto = crypto;

        _net.StartListening();
        AttachCallService();

        await EnsurePublicKeyUploadedAsync();

        var result = await _net.SendAndWaitAsync(new NetworkPacket(PacketType.GetChats, _myId.ToString()));
        var chats = Deser.DeserJson<List<User>>(result);
        if (chats != null)
        {
            OnUi(() =>
            {
                foreach (var c in chats)
                {
                    if (!ActiveChats.Any(u => u.Id == c.Id))
                    {
                        ActiveChats.Add(c);
                    }
                }
            });
            foreach (var c in chats)
            {
                await _localMessages.SaveUserAsync(c);
            }
        }

        await LoadMyGroups();

        OnUi(() =>
        {
            StatusMessage = $"Добро пожаловать обратно, {user.Username}";
            IsLoginVisible = false;
            IsRegisterVisible = false;
            IsMainVisible = true;
        });
    }


    private const string UndecryptableMessageText = "Не удалось расшифровать сообщение";

    private readonly NetworkService _net = new NetworkService();
    private CallService? _callService;
    public CallViewModel Call { get; } = new();
    public string Greeting { get; } = "LocalMimu v0.1";
    private readonly AppConfig _config = ConfigLoader.Load();

    private string _regName = "";
    private string _regUsername = "";
    private string _regPassword = "";
    private string _username = "";
    private string _password = "";
    private string _draftSearch = "";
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
    private bool _isMainVisible = false;
    private Guid _myId;
    private User? _selectedUser;
    private string _statusMessage = "";
    private bool _isLoginVisible = true;
    private bool _isRegisterVisible = false;
    private bool _isSearchVisible = false;
    private string _search = "";
    private bool _isGroupMenuVisible = false;
    private string _serverIp = "";
    private string _serverPort = "";
    private bool _isServerConfigMenuVisible = false;
    private bool _isUploading;
    private bool _isAuthBusy;
    private string _newMessageText = "";
    private string _searchResultMessage = "";
    private IBrush indicator = Palette.Gray;
    private string? indicatorText = "Ожидание...";
    private int _chatLoadToken;
    private int _reconnectRunning;
    private CancellationTokenSource? _reconnectDelayCts;
    private bool _sidebarSyncPending;
    private DateTime? _lastChatDay;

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
            try
            {
                ConfigLoader.Save(_config);
            }
            catch (Exception ex)
            {
                StatusMessage = $"Не удалось сохранить настройки: {ex.Message}";
                return;
            }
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
        get => _isSearchVisible;
        set => SetProperty(ref _isSearchVisible, value);
    }
    public bool IsGroupMenuVisible
    {
        get => _isGroupMenuVisible;
        set => SetProperty(ref _isGroupMenuVisible, value);
    }
    public bool IsAuthBusy
    {
        get => _isAuthBusy;
        private set => SetProperty(ref _isAuthBusy, value);
    }
    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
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

    public string SearchResultMessage
    {
        get => _searchResultMessage;
        set
        {
            if (SetProperty(ref _searchResultMessage, value))
            {
                OnPropertyChanged(nameof(HasSearchResultMessage));
            }
        }
    }
    public bool HasSearchResultMessage => !string.IsNullOrEmpty(_searchResultMessage);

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
            if (value is null) return;
            var existing = ActiveChats.FirstOrDefault(u => u.Id == value.Id);
            if (existing != null)
            {
                value = existing;
            }
            else
            {
                ActiveChats.Add(value);
                _ = _localMessages.SaveUserAsync(value);
            }
            if (!SetProperty(ref _selectedUser, value)) return;
            if (value != null)
            {
                if (_selectedGroup != null)
                {
                    _selectedGroup = null;
                    OnPropertyChanged(nameof(SelectedGroup));
                }
                if (value.UnreadCount != 0)
                {
                    value.UnreadCount = 0;
                    _ = _localMessages.SaveUserAsync(value);
                }
                CancelSearch();
                int token = Interlocked.Increment(ref _chatLoadToken);
                if (string.IsNullOrEmpty(value.PublicKey))
                {
                    _ = PrepareChatAsync(value, token);
                }
                else
                {
                    _ = LoadChatHistoryCore(value.Id, token);
                }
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
            if (!SetProperty(ref _selectedGroup, value)) return;
            if (value != null)
            {
                if (_selectedUser != null)
                {
                    _selectedUser = null;
                    OnPropertyChanged(nameof(SelectedUser));
                }
                OnUi(() => ChatMessages.Clear());
                int token = Interlocked.Increment(ref _chatLoadToken);
                SetStatus($"Группа: {value.Name}");
                _ = LoadGroupHistoryCore(value.Id, token);
            }
            OnPropertyChanged(nameof(CurrentChatTitle));
            OnPropertyChanged(nameof(CurrentChatSubtitle));
            OnPropertyChanged(nameof(IsChatOpen));
            OnPropertyChanged(nameof(IsGroupSelected));
            OnPropertyChanged(nameof(IsDirectChatOpen));
            OnPropertyChanged(nameof(SelectedChat));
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
            if (value is null) return;
            if (ReferenceEquals(value, _selectedGroup) || ReferenceEquals(value, _selectedUser)) return;
            if (value is GroupChat group)
            {
                SelectedGroup = group;
                return;
            }
            if (value is User user)
            {
                SelectedUser = user;
            }
        }
    }

    public void CloseChat()
    {
        Interlocked.Increment(ref _chatLoadToken);
        if (_selectedUser != null)
        {
            _selectedUser = null;
            OnPropertyChanged(nameof(SelectedUser));
        }
        if (_selectedGroup != null)
        {
            _selectedGroup = null;
            OnPropertyChanged(nameof(SelectedGroup));
        }
        ChatMessages.Clear();
        OnPropertyChanged(nameof(CurrentChatTitle));
        OnPropertyChanged(nameof(CurrentChatSubtitle));
        OnPropertyChanged(nameof(IsChatOpen));
        OnPropertyChanged(nameof(IsGroupSelected));
        OnPropertyChanged(nameof(IsDirectChatOpen));
        OnPropertyChanged(nameof(SelectedChat));
    }

    public bool GoBack()
    {
        if (Call.IsCallVisible)
        {
            return false;
        }
        if (IsGroupMenuVisible)
        {
            IsGroupMenuVisible = false;
            return true;
        }
        if (IsSearchVisible)
        {
            CancelSearch();
            return true;
        }
        if (IsServerConfigMenuVisible)
        {
            IsServerConfigMenuVisible = false;
            return true;
        }
        if (IsRegisterVisible)
        {
            SwitchToLogin();
            return true;
        }
        if (IsMainVisible && IsChatOpen)
        {
            CloseChat();
            return true;
        }
        return false;
    }

    private void ScheduleSidebarSync()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            SyncSidebarItems();
            return;
        }
        if (_sidebarSyncPending) return;
        _sidebarSyncPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _sidebarSyncPending = false;
            SyncSidebarItems();
        });
    }

    private void SyncSidebarItems()
    {
        var desired = new List<object>(Groups.Count + ActiveChats.Count);
        foreach (var group in Groups) desired.Add(group);
        foreach (var chat in ActiveChats) desired.Add(chat);

        for (int i = SidebarItems.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(SidebarItems[i]))
            {
                SidebarItems.RemoveAt(i);
            }
        }
        for (int i = 0; i < desired.Count; i++)
        {
            if (i < SidebarItems.Count && ReferenceEquals(SidebarItems[i], desired[i])) continue;
            int existingIndex = -1;
            for (int j = i + 1; j < SidebarItems.Count; j++)
            {
                if (ReferenceEquals(SidebarItems[j], desired[i]))
                {
                    existingIndex = j;
                    break;
                }
            }
            if (existingIndex >= 0)
            {
                SidebarItems.Move(existingIndex, i);
            }
            else
            {
                SidebarItems.Insert(i, desired[i]);
            }
        }
        while (SidebarItems.Count > desired.Count)
        {
            SidebarItems.RemoveAt(SidebarItems.Count - 1);
        }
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
            OnUi(() =>
            {
                foreach (var group in myGroups)
                {
                    var placeholder = Groups.FirstOrDefault(g => g.Id == group.Id);
                    bool wasSelected = ReferenceEquals(_selectedGroup, placeholder);
                    if (placeholder != null)
                    {
                        Groups.Remove(placeholder);
                    }
                    Groups.Add(group);
                    if (wasSelected)
                    {
                        _selectedGroup = group;
                        OnPropertyChanged(nameof(SelectedGroup));
                        OnPropertyChanged(nameof(SelectedChat));
                    }
                }
            });
            foreach (var group in myGroups)
            {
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

    private void OnChatMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems != null &&
            e.NewStartingIndex == ChatMessages.Count - e.NewItems.Count)
        {
            foreach (var item in e.NewItems)
            {
                if (item is Message msg)
                {
                    AppendChatItem(msg);
                }
            }
            return;
        }
        if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems != null)
        {
            foreach (var item in e.OldItems)
            {
                if (item is Message msg)
                {
                    RemoveChatItem(msg);
                }
            }
            return;
        }
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            ChatItems.Clear();
            _lastChatDay = null;
            return;
        }
        RebuildChatItems();
    }

    private void AppendChatItem(Message msg)
    {
        var day = msg.SentAt.Date;
        if (_lastChatDay == null || day != _lastChatDay.Value)
        {
            ChatItems.Add(new DaySeparator(DayLabel(day)));
            _lastChatDay = day;
        }
        ChatItems.Add(msg);
    }

    private void RemoveChatItem(Message msg)
    {
        int index = ChatItems.IndexOf(msg);
        if (index < 0)
        {
            RebuildChatItems();
            return;
        }
        ChatItems.RemoveAt(index);
        if (index > 0 && ChatItems[index - 1] is DaySeparator &&
            (index >= ChatItems.Count || ChatItems[index] is DaySeparator))
        {
            ChatItems.RemoveAt(index - 1);
        }
        _lastChatDay = ChatItems.Count > 0 && ChatItems[^1] is Message last ? last.SentAt.Date : null;
    }

    private void RebuildChatItems()
    {
        ChatItems.Clear();
        _lastChatDay = null;
        foreach (var msg in ChatMessages)
        {
            AppendChatItem(msg);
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
        if (!shTools.check(DraftSearchText))
        {
            SetStatus("Введите username");
            return;
        }
        try
        {
            var packet = new NetworkPacket(PacketType.SearchUser, DraftSearchText.Trim());
            var result = await _net.SendAndWaitAsync(packet);
            var user = Deser.DeserJson<User>(result);
            if (user == null)
            {
                SetStatus("Такого пользователя не существует");
                return;
            }
            if (DraftedMembers.Any(u => u.Id == user.Id))
            {
                SetStatus("Уже в списке");
                return;
            }
            DraftedMembers.Add(user);
            DraftSearchText = "";
            SetStatus($"@{user.Username} добавлен в группу");
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка поиска: {ex.Message}");
        }
    }

    public async Task CreateGroupCommand()
    {
        if (!shTools.check(NewGroupName))
        {
            SetStatus("Введите название группы");
            return;
        }
        if (DraftedMembers.Count == 0)
        {
            SetStatus("Добавьте хотя бы одного участника");
            return;
        }
        try
        {
            List<Guid> memberIds = DraftedMembers.Select(u => u.Id).ToList();
            if (!await CreateGroupReq(NewGroupName.Trim(), memberIds))
            {
                return;
            }
            NewGroupName = "";
            DraftedMembers.Clear();
            IsGroupMenuVisible = false;
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка создания группы: {ex.Message}");
        }
    }

    private async Task ReconnectLoopAsync()
    {
        if (Interlocked.CompareExchange(ref _reconnectRunning, 1, 0) != 0)
        {
            return;
        }
        try
        {
            int delay = 1000;
            while (true)
            {
                OnUi(() =>
                {
                    IndicatorColor = Palette.Yellow;
                    IndicatorText = "Соединение";
                });
                try
                {
                    var session = _sessionManager.LoadSession();
                    if (session == null)
                    {
                        ReturnToLogin("Требуется вход");
                        break;
                    }
                    await AutoLoginAsync(session);
                    OnUi(() =>
                    {
                        IndicatorColor = Palette.Green;
                        IndicatorText = "Подключено";
                    });
                    break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[NET] Ошибка переподключения: {ex.Message}");
                    if (_sessionManager.LoadSession() == null)
                    {
                        ReturnToLogin("Сессия истекла, войдите снова");
                        break;
                    }

                    delay = Math.Min(delay * 2, 30000);
                    OnUi(() => IndicatorText = $"Повтор через {delay / 1000} сек...");

                    var delayCts = new CancellationTokenSource();
                    _reconnectDelayCts = delayCts;
                    try
                    {
                        await Task.Delay(delay, delayCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        delay = 1000;
                    }
                    finally
                    {
                        if (ReferenceEquals(_reconnectDelayCts, delayCts))
                        {
                            _reconnectDelayCts = null;
                        }
                        delayCts.Dispose();
                    }
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _reconnectRunning, 0);
        }
    }

    private void ReturnToLogin(string status)
    {
        OnUi(() =>
        {
            IndicatorColor = Palette.Gray;
            IndicatorText = "Нет сети";
            StatusMessage = status;
            IsLoginVisible = true;
            IsRegisterVisible = false;
            IsMainVisible = false;
        });
    }

    private void StatingConnection(ConnectionStates? states)
    {
        if (states == ConnectionStates.Connected)
        {
            OnUi(() =>
            {
                IndicatorText = "Подключено";
                IndicatorColor = Palette.Green;
            });
        }
        if (states == ConnectionStates.Connecting)
        {
            OnUi(() =>
            {
                IndicatorText = "Соединение";
                IndicatorColor = Palette.Yellow;
            });
        }
        if (states == ConnectionStates.Disconnected)
        {
            OnUi(() =>
            {
                IndicatorText = "Нет сети";
                IndicatorColor = Palette.Gray;
                DetachCallService();
            });
            _ = ReconnectLoopAsync();
        }
    }

    private void AttachCallService()
    {
        Guid myId = _myId;
        OnUi(() =>
        {
            DetachCallService();
            _callService = new CallService(_net, myId, _config.ForceTurnRelay);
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
        if (Volatile.Read(ref _reconnectRunning) == 0)
        {
            _ = ReconnectLoopAsync();
            return;
        }
        OnUi(() =>
        {
            IndicatorColor = Palette.Yellow;
            IndicatorText = "Соединение";
        });
        _reconnectDelayCts?.Cancel();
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
    private async Task ProcessIncomingMessageAsync(Message msg)
    {
        try
        {
<<<<<<< HEAD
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
=======
            var senderName = string.IsNullOrWhiteSpace(msg.SenderUsername) ? "Unknown" : msg.SenderUsername;
            User user = await Dispatcher.UIThread.InvokeAsync(() =>
>>>>>>> frontendmaxxing
            {
                var existing = ActiveChats.FirstOrDefault(i => i.Id == msg.SenderID);
                if (existing == null)
                {
                    existing = new User(senderName, senderName) { Id = msg.SenderID };
                    ActiveChats.Add(existing);
                }
                return existing;
            });

            if (string.IsNullOrEmpty(user.PublicKey))
            {
                await FetchPublicKeyAsync(user);
            }

            var decryptedText = TryDecryptMessageText(msg, null, user.PublicKey);
            if (decryptedText != null)
            {
                msg.Text = decryptedText;
            }
            else if (Deser.DeserJson<EncryptedPayload>(msg.Text ?? string.Empty) != null)
            {
                msg.Text = UndecryptableMessageText;
            }

            OnUi(() =>
            {
                if (SelectedUser != null && msg.SenderID == SelectedUser.Id)
                {
                    if (ChatMessages.All(m => m.Id != msg.Id))
                    {
                        ChatMessages.Add(msg);
                    }
                }
                else
                {
                    StatusMessage = $"Новое сообщение от {msg.SenderUsername}";
                }
                user.LastMessageText = msg.Text;
                lock (_stateLock)
                {
                    _lastMessageInfo[msg.SenderID] = new LastMessageInfo { Time = DateTime.Now, Status = MessageStatus.Delivered, IsOwn = false };
                    _lastOwnMsgIds.Remove(msg.SenderID);
                }
                if (SelectedUser == null || SelectedUser.Id != msg.SenderID)
                {
                    user.UnreadCount++;
                    _ = _localMessages.SaveUserAsync(user);
                }
            });
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка приёма сообщения: {ex.Message}");
        }
    }

    private void HandleIncomingMessage(Message msg)
    {
        _ = ProcessIncomingMessageAsync(msg);
    }

    public void FlaggingSearch()
    {
        SearchResult.Clear();
        SearchResultMessage = "";
        IsSearchVisible = true;
    }

    public void CancelSearch()
    {
        SearchingText = "";
        SearchResultMessage = "";
        IsSearchVisible = false;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsSearchVisible)
            {
                SearchResult.Clear();
            }
        });
    }

    public async Task LoadChatHistory(Guid targetId)
    {
        int token = Interlocked.Increment(ref _chatLoadToken);
        await LoadChatHistoryCore(targetId, token);
    }

    private async Task LoadChatHistoryCore(Guid targetId, int token)
    {
        try
        {
            User? peer;
            if (Dispatcher.UIThread.CheckAccess())
            {
                peer = SelectedUser?.Id == targetId ? SelectedUser : ActiveChats.FirstOrDefault(u => u.Id == targetId);
            }
            else
            {
                peer = await Dispatcher.UIThread.InvokeAsync(() =>
                    SelectedUser?.Id == targetId ? SelectedUser : ActiveChats.FirstOrDefault(u => u.Id == targetId));
            }
            string? peerPublicKey = peer?.PublicKey;
            string peerUsername = peer?.Username ?? "";
            var localHistory = new List<Message>();

            if (_myId != Guid.Empty)
            {
                SetStatus($"Загрузка чата с @{peerUsername}...");
                localHistory = await _localMessages.GetChatHistoryAsync(_myId, targetId);
                if (IsStaleChatLoad(targetId, token)) return;

                if (_crypto == null || string.IsNullOrWhiteSpace(peerPublicKey))
                {
                    SetStatus("Публичный ключ собеседника не найден!");
                }

                var decodedLocal = await Task.Run(() => DecodeLocalChatHistory(localHistory, peerPublicKey));
                ApplyChatMessages(targetId, token, decodedLocal);
            }

            var joinedStr = string.Join("|", _myId, targetId);
            var packet = new NetworkPacket(PacketType.GetChatsHistory, joinedStr);
            var result = await _net.SendAndWaitAsync(packet);
            if (IsStaleChatLoad(targetId, token)) return;

            var history = Deser.DeserJson<List<Message>>(result);
            if (history == null)
            {
                SetStatus($"Чат с @{peerUsername}");
                return;
            }

            foreach (var msg in history)
            {
                await _localMessages.SaveMessagesAsync(msg);
            }
            if (IsStaleChatLoad(targetId, token)) return;

            if (SameMessageHistory(localHistory, history))
            {
                SetStatus($"Чат с @{peerUsername}");
                return;
            }

            var localById = new Dictionary<Guid, Message>();
            foreach (var m in localHistory)
            {
                localById[m.Id] = m;
            }
            var decodedServer = await Task.Run(() => DecodeServerChatHistory(history, localById, peerPublicKey));
            ApplyChatMessages(targetId, token, decodedServer);
            SetStatus($"Чат с @{peerUsername}");
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка загрузки истории: {ex.Message}");
        }
    }

    private bool IsStaleChatLoad(Guid targetId, int token)
    {
        return Volatile.Read(ref _chatLoadToken) != token || SelectedUser?.Id != targetId;
    }

    private void ApplyChatMessages(Guid targetId, int token, List<Message> messages)
    {
        void Apply()
        {
            if (Volatile.Read(ref _chatLoadToken) != token || SelectedUser?.Id != targetId) return;
            ChatMessages.Clear();
            foreach (var message in messages)
            {
                ChatMessages.Add(message);
            }
        }
        OnUi(Apply);
    }

    private static bool SameMessageHistory(List<Message> local, List<Message> server)
    {
        if (local.Count != server.Count) return false;
        for (int i = 0; i < local.Count; i++)
        {
            if (local[i].Id != server[i].Id) return false;
        }
        return true;
    }

    private static Message CloneMessage(Message source)
    {
        return new Message(source.Text ?? "", source.SenderID, source.ReceiverID, source.Type)
        {
            Id = source.Id,
            SentAt = source.SentAt,
            Status = source.Status,
            SenderUsername = source.SenderUsername
        };
    }

    private List<Message> DecodeLocalChatHistory(List<Message> history, string? peerPublicKey)
    {
        var result = new List<Message>(history.Count);
        foreach (var original in history)
        {
            var display = CloneMessage(original);
            var decrypted = TryDecryptMessageText(display, null, peerPublicKey);
            if (decrypted != null)
            {
                display.Text = decrypted;
            }
            else if (Deser.DeserJson<EncryptedPayload>(display.Text ?? string.Empty) != null)
            {
                display.Text = UndecryptableMessageText;
            }
            result.Add(display);
        }
        return result;
    }

    private List<Message> DecodeServerChatHistory(List<Message> history, Dictionary<Guid, Message> localById, string? peerPublicKey)
    {
        var result = new List<Message>(history.Count);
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
            result.Add(msg);
        }
        return result;
    }


    public async Task SearchingUserAsync()
    {
        if (!shTools.check(SearchingText))
        {
            SetStatus("Введите имя пользователя для поиска");
            return;
        }
        try
        {
            var packet = new NetworkPacket(PacketType.SearchUser, SearchingText.Trim());
            FlaggingSearch();
            var result = await _net.SendAndWaitAsync(packet);
            var user = Deser.DeserJson<User>(result);
            if (user == null)
            {
                SearchResultMessage = "Пользователь не найден";
                SetStatus("Пользователь не найден");
                return;
            }
            SearchResult.Add(user);
            SearchResultMessage = "";
            SetStatus($"Найден пользователь @{user.Username}");
        }
        catch (Exception ex)
        {
            SearchResultMessage = "Ошибка поиска";
            SetStatus($"Ошибка поиска: {ex.Message}");
        }
    }

    public async Task<bool> CreateGroupReq(string GroupName, List<Guid> members)
    {
        var createReq = new CreateGroupPayload() { GroupName = GroupName, MemberIds = members, IsGroup = true };
        var seringReq = Deser.SerJson(createReq);
        var networkPacket = new NetworkPacket(PacketType.CreateGroup, seringReq);
        var answer = await _net.SendAndWaitAsync(networkPacket);
        var deseringAnswer = Deser.DeserJson<GroupChat>(answer);
        if (deseringAnswer == null)
        {
            SetStatus("Сервер не смог создать группу");
            return false;
        }
        OnUi(() =>
        {
            var existing = Groups.FirstOrDefault(g => g.Id == deseringAnswer.Id);
            if (existing != null)
            {
                Groups.Remove(existing);
            }
            Groups.Add(deseringAnswer);
            SelectedGroup = deseringAnswer;
        });
        foreach (var memberId in deseringAnswer.Members)
        {
            RememberGroupMember(deseringAnswer.Id, memberId);
        }
        await DistributeMyGroupKey(deseringAnswer.Id, deseringAnswer.Members);
        return true;
    }

    private readonly Dictionary<Guid, byte[]> _myGroupKeys = new();
    private readonly Dictionary<Guid, HashSet<Guid>> _groupKeySentTo = new();
    private readonly Dictionary<Guid, HashSet<Guid>> _knownGroupMembers = new();
    private readonly Dictionary<Guid, LastMessageInfo> _lastMessageInfo = new();
    private readonly Dictionary<Guid, Guid> _lastOwnMsgIds = new();

    public LastMessageInfo? GetLastMessageInfo(Guid userId)
    {
        lock (_stateLock)
        {
            return _lastMessageInfo.TryGetValue(userId, out var info) ? info : null;
        }
    }

    private byte[] EnsureMyGroupKey(Guid groupId)
    {
        lock (_stateLock)
        {
            if (!_myGroupKeys.TryGetValue(groupId, out var key))
            {
                key = _crypto!.GenerateSenderKeys();
                _myGroupKeys[groupId] = key;
                _vault.KeyWrite(groupId, _myId, key);
            }
            return key;
        }
    }

    private void RememberGroupMember(Guid groupId, Guid memberId)
    {
        lock (_stateLock)
        {
            if (!_knownGroupMembers.TryGetValue(groupId, out var set))
            {
                set = new HashSet<Guid>();
                _knownGroupMembers[groupId] = set;
            }
            set.Add(memberId);
        }
    }

    private async Task DistributeMyGroupKey(Guid groupId, List<Guid>? targets = null)
    {
        if (_crypto == null)
        {
            return;
        }
        byte[] mySenderKey = EnsureMyGroupKey(groupId);
        List<Guid> targetList;
        lock (_stateLock)
        {
            if (targets == null)
            {
                targetList = _knownGroupMembers.TryGetValue(groupId, out var known) ? known.ToList() : new List<Guid>();
            }
            else
            {
                targetList = targets.ToList();
            }
        }
        foreach (var targetId in targetList.Distinct())
        {
            if (targetId == _myId)
            {
                continue;
            }
            lock (_stateLock)
            {
                if (_groupKeySentTo.TryGetValue(groupId, out var sent) && sent.Contains(targetId))
                {
                    continue;
                }
            }
            try
            {
                var packet = new NetworkPacket(PacketType.GetPublicKey, targetId.ToString());
                var answer = await _net.SendAndWaitAsync(packet);
                var id = answer?.Split('|');
                if (id == null || id.Length < 2 || string.IsNullOrEmpty(id[1]) || !Guid.TryParse(id[0], out var userId))
                {
                    continue;
                }
                var sharedSecret = _crypto.GetSharedSecret(id[1]);
                EncryptedPayload encMyKey;
                try
                {
                    encMyKey = _crypto.EncryptBytes(mySenderKey, sharedSecret);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(sharedSecret);
                }
                var serEncKey = Deser.SerJson(encMyKey);
                var groupPayload = new GroupKeyPayload() { SenderId = _myId, GroupId = groupId, TargetUserId = userId, EncryptedSenderKeyBase64 = serEncKey };
                var seringPayload = Deser.SerJson(groupPayload);
                await _net.SendPacket(new NetworkPacket(PacketType.SendingGroupKey, seringPayload));
                lock (_stateLock)
                {
                    if (!_groupKeySentTo.TryGetValue(groupId, out var sent))
                    {
                        sent = new HashSet<Guid>();
                        _groupKeySentTo[groupId] = sent;
                    }
                    sent.Add(targetId);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[GROUP] Не удалось отправить ключ участнику {targetId}: {ex.Message}");
            }
        }
    }

    public async Task<GroupMessagePayload?> SendGroupMessage(string text, Guid groupId)
    {
        if (_crypto == null)
        {
            SetStatus("Крипто-движок не загружен!");
            return null;
        }
        await DistributeMyGroupKey(groupId);
        byte[]? myKey = _vault.KeyGet(groupId, _myId);
        if (myKey == null)
        {
            SetStatus("Нет ключа этой группы!");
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
        string ip = (ServerIp ?? "").Trim();
        if (!shTools.check(ip))
        {
            StatusMessage = "Адрес сервера не может быть пустым";
            return;
        }
        if (!int.TryParse(ServerPort, out var port) || port < 1 || port > 65535)
        {
            StatusMessage = "Порт должен быть числом от 1 до 65535";
            return;
        }

        _config.ServerIp = ip;
        _config.ServerPort = port;
        try
        {
            ConfigLoader.Save(_config);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось сохранить настройки: {ex.Message}";
            return;
        }
        IsServerConfigMenuVisible = false;
        StatusMessage = $"Сервер: {_config.ServerIp}:{_config.ServerPort}. Вступит в силу при следующем подключении";
    }

    public async Task LoadGroupHistory(Guid groupId)
    {
        int token = Interlocked.Increment(ref _chatLoadToken);
        await LoadGroupHistoryCore(groupId, token);
    }

    private async Task LoadGroupHistoryCore(Guid groupId, int token)
    {
        try
        {
            if (_crypto == null)
            {
                return;
            }
            var localHistory = await _localMessages.GetLocalGroupHistoryAsync(groupId);
            if (IsStaleGroupLoad(groupId, token)) return;
            var names = await GetUsernameSnapshotAsync();
            var decodedLocal = await Task.Run(() => DecodeGroupHistory(groupId, localHistory, names));
            ApplyGroupMessages(groupId, token, decodedLocal);

            try
            {
                var packet = new NetworkPacket(PacketType.GetGroupHistory, groupId.ToString());
                var answer = await _net.SendAndWaitAsync(packet);
                if (IsStaleGroupLoad(groupId, token)) return;
                var serverHistory = Deser.DeserJson<List<GroupMessagePayload>>(answer);
                if (serverHistory == null)
                {
                    return;
                }
                foreach (var payload in serverHistory)
                {
                    await _localMessages.SaveLocalGroupMessageAsync(payload);
                }
                if (IsStaleGroupLoad(groupId, token)) return;
                if (SameGroupHistory(localHistory, serverHistory))
                {
                    return;
                }
                var fresh = await _localMessages.GetLocalGroupHistoryAsync(groupId);
                if (IsStaleGroupLoad(groupId, token)) return;
                var decodedFresh = await Task.Run(() => DecodeGroupHistory(groupId, fresh, names));
                ApplyGroupMessages(groupId, token, decodedFresh);
            }
            catch (Exception Ex)
            {
                Console.WriteLine($"Серверная история недоступна: {Ex.Message}");
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка загрузки истории группы: {ex.Message}");
        }
    }

    private bool IsStaleGroupLoad(Guid groupId, int token)
    {
        return Volatile.Read(ref _chatLoadToken) != token || SelectedGroup?.Id != groupId;
    }

    private async Task<Dictionary<Guid, string>> GetUsernameSnapshotAsync()
    {
        Dictionary<Guid, string> Build()
        {
            var map = new Dictionary<Guid, string>();
            foreach (var user in ActiveChats)
            {
                map[user.Id] = user.Username;
            }
            return map;
        }
        if (Dispatcher.UIThread.CheckAccess())
        {
            return Build();
        }
        return await Dispatcher.UIThread.InvokeAsync(Build);
    }

    private static bool SameGroupHistory(List<GroupMessagePayload> local, List<GroupMessagePayload> server)
    {
        if (local.Count != server.Count) return false;
        for (int i = 0; i < local.Count; i++)
        {
            if (local[i].MessageId != server[i].MessageId) return false;
        }
        return true;
    }

    private (List<Message> Messages, int Failed) DecodeGroupHistory(
        Guid groupId, List<GroupMessagePayload> history, Dictionary<Guid, string> names)
    {
        var messages = new List<Message>(history.Count);
        int failed = 0;
        var crypto = _crypto;
        if (crypto == null)
        {
            return (messages, 0);
        }
        foreach (var payload in history)
        {
            byte[]? senderKey = _vault.KeyGet(groupId, payload.SenderId);
            if (senderKey == null)
            {
                failed++;
                continue;
            }
            var encryptedPayload = Deser.DeserJson<EncryptedPayload>(payload.EncryptedText);
            if (encryptedPayload == null)
            {
                failed++;
                continue;
            }
            try
            {
                string plainText = crypto.Decrypt(encryptedPayload, senderKey);
                string senderName = names.TryGetValue(payload.SenderId, out var username)
                    ? username
                    : payload.SenderId.ToString("N")[..8];
                var msg = new Message(plainText, payload.SenderId, groupId, MessageType.Text)
                {
                    Id = payload.MessageId,
                    SentAt = payload.SentAt,
                    SenderUsername = senderName
                };
                messages.Add(msg);
            }
            catch
            {
                failed++;
            }
        }
        return (messages, failed);
    }

    private void ApplyGroupMessages(Guid groupId, int token, (List<Message> Messages, int Failed) decoded)
    {
        void Apply()
        {
            if (Volatile.Read(ref _chatLoadToken) != token || SelectedGroup?.Id != groupId) return;
            ChatMessages.Clear();
            foreach (var message in decoded.Messages)
            {
                ChatMessages.Add(message);
            }
            if (decoded.Failed > 0)
            {
                StatusMessage = "Не удалось расшифровать часть сообщений группы";
            }
        }
        OnUi(Apply);
    }

    private void EnsureGroupPlaceholder(Guid groupId)
    {
        OnUi(() =>
        {
            if (Groups.Any(g => g.Id == groupId))
            {
                return;
            }
            Groups.Add(new GroupChat()
            {
                Id = groupId,
                Name = $"Группа {groupId.ToString("N")[..6]}",
                OwnerId = Guid.Empty,
                Members = new List<Guid>()
            });
        });
    }

    private void HandleGroupMessage(GroupMessagePayload msg)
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

            string fallbackName = payload.SenderId.ToString("N")[..8];
            string senderName = await Dispatcher.UIThread.InvokeAsync(() =>
                ActiveChats.FirstOrDefault(u => u.Id == payload.SenderId)?.Username ?? fallbackName);

            EnsureGroupPlaceholder(payload.GroupId);

            var displayMsg = new Message(plainText, payload.SenderId, payload.GroupId, MessageType.Text)
            {
                Id = payload.MessageId,
                SentAt = payload.SentAt,
                SenderUsername = senderName
            };

            OnUi(() =>
            {
                if (SelectedGroup != null && SelectedGroup.Id == payload.GroupId)
                {
                    if (ChatMessages.All(m => m.Id != displayMsg.Id))
                    {
                        ChatMessages.Add(displayMsg);
                    }
                }
                else
                {
                    StatusMessage = "Новое сообщение в группе";
                }
            });
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка группового сообщения: {ex.Message}");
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
            if (parts == null || parts.Length < 2 || string.IsNullOrEmpty(parts[1]))
            {
                return;
            }
            byte[] sharedSecret = _crypto.GetSharedSecret(parts[1]);
            byte[] cleanKey;
            try
            {
                cleanKey = _crypto.DecryptBytesToBytes(encryptedKey, sharedSecret);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(sharedSecret);
            }
            _vault.KeyWrite(payload.GroupId, payload.SenderId, cleanKey);

            var ser = Deser.SerJson(payload);
            await _net.SendPacket(new NetworkPacket(PacketType.AckGroupKey, ser));

            RememberGroupMember(payload.GroupId, payload.SenderId);
            await DistributeMyGroupKey(payload.GroupId, new List<Guid> { payload.SenderId });

            bool known = await Dispatcher.UIThread.InvokeAsync(() => Groups.Any(g => g.Id == payload.GroupId));
            bool selected = await Dispatcher.UIThread.InvokeAsync(() => SelectedGroup?.Id == payload.GroupId);
            EnsureGroupPlaceholder(payload.GroupId);
            if (selected)
            {
                _ = LoadGroupHistory(payload.GroupId);
            }
            if (!known)
            {
                _ = LoadMyGroups();
            }
            SetStatus(known ? "Ключ группы получен" : "Тебя добавили в группу");
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка ключа группы: {ex.Message}");
        }
    }

    public async Task OnLogClicked()
    {
        if (IsAuthBusy)
        {
            return;
        }
        if (!shTools.check(Username) || !shTools.check(Password))
        {
            SetStatus("Заполните все поля!");
            return;
        }

        IsAuthBusy = true;
        try
        {
            string username = Username.Trim();
            string password = Password;
            SetStatus("Подключение к серверу...");
            await _net.ConnectAsync(_config.ServerIp, _config.ServerPort);

            SetStatus("Вход...");
            var user = await _net.AuthenticateAsync(new LoginPayload(username, password));
            if (user == null)
            {
                SetStatus("Неверный логин или пароль");
                return;
            }

            var privateKey = _sessionManager.LoadPrivateKey();
            if (privateKey == null)
            {
                SetStatus("Критическая ошибка! Приватный ключ не найден.");
                return;
            }
            var crypto = new CryptoEngine();
            try
            {
                crypto.LoadMyPrivateKey(privateKey);
            }
            catch (Exception ex)
            {
                crypto.Dispose();
                SetStatus($"Ошибка приватного ключа: {ex.Message}");
                return;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(privateKey);
            }

            _myId = user.Id;
            MyUsername = user.Username;
            _crypto?.Dispose();
            _crypto = crypto;
            _net.StartListening();
            AttachCallService();

            await EnsurePublicKeyUploadedAsync();

            SetStatus("Загрузка чатов...");
            var result = await _net.SendAndWaitAsync(new NetworkPacket(PacketType.GetChats, _myId.ToString()));
            var chats = Deser.DeserJson<List<User>>(result);

            CloseChat();
            Groups.Clear();
            ActiveChats.Clear();
            if (chats != null)
            {
                foreach (var c in chats)
                {
                    ActiveChats.Add(c);
                    await _localMessages.SaveUserAsync(c);
                }
            }

            await LoadMyGroups();

            _sessionManager.SaveSession(user.Username, password, user.Id, _config.ServerIp);
            StatusMessage = $"Добро пожаловать, {user.Username}";
            IsLoginVisible = false;
            IsRegisterVisible = false;
            IsMainVisible = true;
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка входа: {ex.Message}");
        }
        finally
        {
            IsAuthBusy = false;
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
            string text = NewMessageText;

            if (SelectedGroup != null)
            {
                var groupId = SelectedGroup.Id;
                var sentGroupMsg = await SendGroupMessage(text, groupId);
                if (sentGroupMsg == null)
                {
                    return;
                }
                await _localMessages.SaveLocalGroupMessageAsync(sentGroupMsg);
                var groupDisplayMsg = new Message(text, _myId, groupId, MessageType.Text)
                {
                    Id = sentGroupMsg.MessageId,
                    SentAt = sentGroupMsg.SentAt
                };
                OnUi(() =>
                {
                    if (SelectedGroup?.Id == groupId)
                    {
                        ChatMessages.Add(groupDisplayMsg);
                    }
                    if (NewMessageText == text)
                    {
                        NewMessageText = "";
                    }
                });
                return;
            }

            var peer = SelectedUser;
            if (peer == null)
            {
                return;
            }
            if (string.IsNullOrEmpty(peer.PublicKey))
            {
                await FetchPublicKeyAsync(peer);
            }

            var crypto = _crypto;
            if (crypto == null)
            {
                SetStatus("Твой приватный ключ не загружен!");
                return;
            }
            if (string.IsNullOrEmpty(peer.PublicKey))
            {
                SetStatus("У собеседника нет публичного ключа!");
                return;
            }

            var msg = new Message(Deser.SerJson(EncryptForPeer(text, peer.PublicKey)), _myId, peer.Id, MessageType.Text)
            {
                Status = MessageStatus.Pending
            };
            await _localMessages.SaveMessagesAsync(CreateLocalMessageCopy(msg, text));
            await _net.SendPacket(new NetworkPacket(PacketType.ChatMessage, Deser.SerJson(msg)));

            var displayMsg = new Message(text, _myId, peer.Id, MessageType.Text)
            {
                Id = msg.Id,
                SentAt = msg.SentAt,
                Status = MessageStatus.Sent
            };

            OnUi(() =>
            {
                var chatUser = ActiveChats.FirstOrDefault(u => u.Id == peer.Id) ?? peer;
                lock (_stateLock)
                {
                    _lastMessageInfo[chatUser.Id] = new LastMessageInfo { Time = msg.SentAt, Status = MessageStatus.Sent, IsOwn = true };
                    _lastOwnMsgIds[chatUser.Id] = msg.Id;
                }
                chatUser.LastMessageText = $"Вы: {text}";
                _ = _localMessages.SaveUserAsync(chatUser);
                if (SelectedUser?.Id == peer.Id)
                {
                    ChatMessages.Add(displayMsg);
                }
                if (NewMessageText == text)
                {
                    NewMessageText = "";
                }
            });
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка отправки: {ex.Message}");
        }
    }

    private async Task PrepareChatAsync(User user, int token)
    {
        if (string.IsNullOrEmpty(user.PublicKey))
        {
            await FetchPublicKeyAsync(user);
        }
        if (Volatile.Read(ref _chatLoadToken) != token || SelectedUser?.Id != user.Id)
        {
            return;
        }
        await LoadChatHistoryCore(user.Id, token);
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
            SetStatus($"Не удалось обновить публичный ключ: {ex.Message}");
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

            if (parts != null && parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
            {
                user.PublicKey = parts[1];
                await _localMessages.SaveUserAsync(user);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка загрузки ключа: {ex.Message}");
        }
    }

    public async Task OnRegisterClick()
    {
        if (IsAuthBusy)
        {
            return;
        }
        if (!shTools.check(RegName) || !shTools.check(RegUsername) || !shTools.check(RegPassword))
        {
            SetStatus("Заполните все поля!");
            return;
        }

        IsAuthBusy = true;
        try
        {
            string publicKey;
            using (var crypto = new CryptoEngine())
            {
                publicKey = crypto.GetMyPublicKeyBase64();
                var privateKey = crypto.ExportMyPrivateKey();
                try
                {
                    _sessionManager.SavePrivateKey(privateKey);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(privateKey);
                }
            }

            string name = RegName.Trim();
            string username = RegUsername.Trim();
            var payload = new RegisterPayload(name, username, RegPassword, publicKey);
            var success = await _net.RegisterAsync(payload);
            if (success)
            {
                Username = username;
                SwitchToLogin();
                StatusMessage = "Успешная регистрация, теперь войдите";
                RegName = "";
                RegUsername = "";
                RegPassword = "";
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
        finally
        {
            IsAuthBusy = false;
        }
    }


}
