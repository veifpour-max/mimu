using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LocalMimu.Models;
using LocalMimu.Repositories;
using System.Security.Cryptography.X509Certificates;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;

ConcurrentDictionary<Guid, ClientConnection> _clients = new();
ConcurrentDictionary<string, int> _failedAttempts = new();
ConcurrentDictionary<string, DateTime> _bannedIps = new();
ConcurrentDictionary<Guid, GroupChat> _activeGroups = new();

ServerConfig serverConf = ServerConfigLoader.Load();

byte[] TurnSharedSecret = Encoding.UTF8.GetBytes(serverConf.TurnSharedSecret);
string TurnServerUrl = serverConf.TurnServerUrl;

LimitedReadLine limitedRead = new();

UsersRepository repo = new UsersRepository(DbConfig.ConnectionString);

MessagesRepository msgRepo = new MessagesRepository(DbConfig.ConnectionString);

GroupsRepository groupsRepo = new GroupsRepository(DbConfig.ConnectionString);

X509Certificate2 serverCert = new X509Certificate2("server.pfx", "12345");

MinioService _minio = new(serverConf);

object _lock = new object();

TcpListener server = new TcpListener(IPAddress.Any, serverConf.GlobalPort);

server.Start();

await DbInitializer.Initialize();

try
{
    foreach (var loadedGroup in await groupsRepo.GetAllAsync())
    {
        _activeGroups.TryAdd(loadedGroup.Id, loadedGroup);
    }
}
catch (Exception loadEx)
{
    Console.WriteLine($"[Server] Ошибка загрузки групп из БД: {loadEx}");
}

Console.WriteLine($"[Server] Загружено групп из БД: {_activeGroups.Count}");

Console.WriteLine("Сервер запущен. Ожидание подключения...");

while (true)
{
    TcpClient client = await server.AcceptTcpClientAsync();

    Console.WriteLine($"[Server] Клиент подключен!");
    _ = HandleClientAsync(client, msgRepo);

}
async Task HandleClientAsync(TcpClient client, MessagesRepository messagesRepository)
{
    string ip = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
    if (_bannedIps.TryGetValue(ip, out DateTime timeNow))
    {
        if (DateTime.UtcNow < timeNow)
        {
            client.Close();
            return;
        }
        else
        {
            _bannedIps.TryRemove(ip, out _);
        }
    }
    var stream = client.GetStream();
    var sslStream = new SslStream(stream, false);

    try
    {
        await sslStream.AuthenticateAsServerAsync(serverCert, clientCertificateRequired: false, checkCertificateRevocation: true);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Ошибка рукопожатия: {ex.Message}");
        client.Close();
        return;
    }
    var writer = new StreamWriter(sslStream) { AutoFlush = true };
    var reader = new StreamReader(sslStream);
    var connection = new ClientConnection { Writer = writer, Client = client };
    Guid assignedId = Guid.Empty;
    bool authenticated = false;
    int failedAuthAttempts = 0;
    int emptyReads = 0;

    while (!authenticated)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var received = await limitedRead.ReadLineLimitedAsync(reader, cts.Token);

            if (received == null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(received))
            {
                if (++emptyReads >= 10)
                {
                    Console.WriteLine($"[SECURITY] {ip}: слишком много пустых пакетов до аутентификации");
                    break;
                }
                continue;
            }
            emptyReads = 0;

            var authPacket = JsonSerializer.Deserialize<NetworkPacket>(received);
            if (authPacket == null)
            {
                Console.WriteLine($"[SECURITY] {ip}: пустой пакет до аутентификации");
                break;
            }

            if (authPacket.Type == PacketType.Auth)
            {
                Console.WriteLine("Пакет Auth дошел до сервера.");
                var data = Deser.DeserJson<LoginPayload>(authPacket.PayLoad);
                if (data == null ||
                    string.IsNullOrWhiteSpace(data.Username) ||
                    string.IsNullOrWhiteSpace(data.Password))
                {
                    Console.WriteLine($"[SECURITY] {ip}: некорректный Auth");
                    break;
                }

                User? user = await repo.AuthAsync(data.Username, data.Password);
                if (user != null && user.Id == Guid.Empty)
                {
                    Console.WriteLine($"[SECURITY] {ip}: пользователь с пустым ID отклонён");
                    break;
                }
                if (user != null)
                {
                    var serUser = Deser.SerJson(user);
                    var packet = new NetworkPacket(PacketType.ServerResponse, serUser);
                    packet.RequestId = authPacket.RequestId;
                    var final = Deser.SerJson(packet);
                    _failedAttempts.TryRemove(ip, out _);
                    await connection.SendAsync(final);
                    _clients[user.Id] = connection;
                    assignedId = user.Id;
                    authenticated = true;
                    break;
                }

                failedAuthAttempts++;
                _failedAttempts.AddOrUpdate(ip, 1, (key, oldValue) => oldValue + 1);
                bool shouldBan = failedAuthAttempts >= 5;
                if (shouldBan)
                {
                    _bannedIps[ip] = DateTime.UtcNow.AddMinutes(15);
                    Console.WriteLine($"{ip} заблокирован на 15 минут за брутфорс/попытку неправомерного доступа");
                }

                var denyPacket = new NetworkPacket(PacketType.ServerResponse, "ERROR|FORBIDDEN");
                denyPacket.RequestId = authPacket.RequestId;
                await connection.SendAsync(Deser.SerJson(denyPacket));

                if (shouldBan)
                {
                    break;
                }
                Console.WriteLine("Ошибка авторизации: неверный пароль");
                continue;
            }

            if (authPacket.Type == PacketType.Register)
            {
                var data = Deser.DeserJson<RegisterPayload>(authPacket.PayLoad);
                if (data == null ||
                    data.id == Guid.Empty ||
                    string.IsNullOrWhiteSpace(data.Name) ||
                    string.IsNullOrWhiteSpace(data.Username) ||
                    string.IsNullOrWhiteSpace(data.Password))
                {
                    Console.WriteLine($"[SECURITY] {ip}: некорректный Register");
                    var invalid = new NetworkPacket(PacketType.ServerResponse, "ERROR|INVALID_PAYLOAD");
                    invalid.RequestId = authPacket.RequestId;
                    await connection.SendAsync(Deser.SerJson(invalid));
                    break;
                }

                bool success = await repo.Register(data.id, data.Name, data.Username, data.Password, data.PublicKey);
                if (success)
                {
                    var netAnswer = new NetworkPacket(PacketType.ServerResponse, "OK");
                    netAnswer.RequestId = authPacket.RequestId;
                    await connection.SendAsync(Deser.SerJson(netAnswer));
                    _clients[data.id] = connection;
                    assignedId = data.id;
                    _failedAttempts.TryRemove(ip, out _);
                    authenticated = true;
                    Console.WriteLine($"Клиент успешно зарегистрирован: {assignedId}");
                    break;
                }

                failedAuthAttempts++;
                _failedAttempts.AddOrUpdate(ip, 1, (key, oldValue) => oldValue + 1);
                bool shouldBanRegister = failedAuthAttempts >= 5;
                if (shouldBanRegister)
                {
                    _bannedIps[ip] = DateTime.UtcNow.AddMinutes(15);
                    Console.WriteLine($"{ip} заблокирован на 15 минут за брутфорс/попытку неправомерного доступа");
                }

                var alert = new NetworkPacket(PacketType.ServerResponse, "ERROR|USERNAME_TAKEN");
                alert.RequestId = authPacket.RequestId;
                await connection.SendAsync(Deser.SerJson(alert));

                if (shouldBanRegister)
                {
                    break;
                }
                continue;
            }

            Console.WriteLine($"[SECURITY] {ip}: пакет {(int)authPacket.Type} до аутентификации");
            break;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Не удалось войти. {ex.Message}");
            break;
        }
    }

    if (!authenticated)
    {
        Console.WriteLine($"[SECURITY] {ip}: соединение закрыто до аутентификации");
        client.Close();
        return;
    }

    _ = Task.Run(async () =>
            {
                try
                {
                    while (client.Connected)
                    {
                        await Task.Delay(30000);
                        var ping = new NetworkPacket(PacketType.Ping, "");
                        var serPing = Deser.SerJson(ping);
                        await connection.SendAsync(serPing);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Клиент отвалился по таймауту {ex.Message}");
                }
                finally
                {
                    client.Close();
                }
            });

    while (true)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var received = await limitedRead.ReadLineLimitedAsync(reader, cts.Token);
            if (received == null)
            {
                break;
            }
            if (string.IsNullOrWhiteSpace(received))
            {
                continue;
            }
            NetworkPacket? msg;
            try
            {
                msg = JsonSerializer.Deserialize<NetworkPacket>(received);
            }
            catch (JsonException jsonEx)
            {
                Console.WriteLine($"Мусорный пакет от {assignedId}: {jsonEx.Message}");
                continue;
            }
            if (msg == null)
            {
                continue;
            }
            Console.WriteLine($"Прилетел пакет: {(int)msg.Type}");

            if (msg != null && msg.Type == PacketType.ChatMessage)
            {
                Console.WriteLine($"[DEBUG] Распарсил пакет. Type в цифрах: {(int)msg.Type}. Type в тексте: {msg.Type}");
                Console.WriteLine($"Сервер получил чат-пакет {msg.Type} | Перессылка.");
                var finalMsg = JsonSerializer.Deserialize<Message>(msg.PayLoad);
                if (finalMsg == null || finalMsg.SenderID != assignedId)
                {
                    Console.WriteLine($"{assignedId} прислал чужой SenderID ({finalMsg?.SenderID}). Пакет отброшен.");
                    continue;
                }
                var sender = await repo.GetUserById(finalMsg.SenderID);
                finalMsg.SenderUsername = sender != null ? sender.Username : "Unknown";
                var finalAnswermsg = Deser.SerJson(finalMsg);
                msg.PayLoad = finalAnswermsg;
                var final = Deser.SerJson(msg);
                await SendPrivateMessage(finalMsg, final);
                await msgRepo.SaveMessagesAsync(finalMsg);
                Console.WriteLine($"[{finalMsg.SentAt:HH:mm:ss}] от {finalMsg.SenderID} до {finalMsg.ReceiverID}: {finalMsg.Text}");
            }

            else if (msg != null && msg.Type == PacketType.SearchUser)
            {
                Console.WriteLine($"[DEBUG] Распарсил пакет. Type в цифрах: {(int)msg.Type}. Type в тексте: {msg.Type}");
                var findingTheUser = await repo.FindByUsername(msg.PayLoad);
                var SearchJson = JsonSerializer.Serialize(findingTheUser);
                var ServerResponsing = new NetworkPacket(PacketType.ServerResponse, SearchJson);
                ServerResponsing.RequestId = msg.RequestId;
                var finalData = JsonSerializer.Serialize(ServerResponsing);
                await writer.WriteLineAsync(finalData);
                Console.WriteLine($"Ответ отправлен");

            }
            else if (msg != null && msg.Type == PacketType.GetChats)
            {
                Console.WriteLine($"[DEBUG] Распарсил пакет. Type в цифрах: {(int)msg.Type}. Type в тексте: {msg.Type}");
                Console.WriteLine($"Получен запрос чатов от пользователя: {msg.PayLoad}");
                Guid desering = Guid.Parse(msg.PayLoad);
                if (desering != assignedId)
                {
                    Console.WriteLine($"Отправитель {assignedId} пытается получить доступ к чужому.");
                    var alert = new NetworkPacket(PacketType.ServerResponse, "ERROR|FORBIDDEN");
                    alert.RequestId = msg.RequestId;
                    await connection.SendAsync(Deser.SerJson(alert));
                    continue;
                }

                List<Guid> checking = await msgRepo.GetContactIdsAsync(desering);
                List<User> contactUser = new List<User>();

                foreach (var user in checking)
                {
                    User? u = await repo.GetUserById(user);
                    if (u != null)
                    {
                        contactUser.Add(u);
                    }
                }
                var jsonList = Deser.SerJson(contactUser);
                var packet = new NetworkPacket(PacketType.ServerResponse, jsonList);
                packet.RequestId = msg.RequestId;
                var finalpacket = Deser.SerJson(packet);
                await writer.WriteLineAsync(finalpacket);
                Console.WriteLine($"Отправлен список чатов ({checking.Count} шт.) для {desering}");
            }
            else if (msg != null && msg.Type == PacketType.GetChatsHistory)
            {
                Console.WriteLine($"[DEBUG] Распарсил пакет. Type в цифрах: {(int)msg.Type}. Type в тексте: {msg.Type}");
                var makedResult = msg.PayLoad.Split('|');
                Guid myId = Guid.Parse(makedResult[0]);
                Guid receiverId = Guid.Parse(makedResult[1]);

                if (myId != assignedId)
                {
                    Console.WriteLine($"Отправитель {assignedId} пытается получить доступ к чужому.");
                    var alert = new NetworkPacket(PacketType.ServerResponse, "ERROR|FORBIDDEN");
                    alert.RequestId = msg.RequestId;
                    await connection.SendAsync(Deser.SerJson(alert));
                    continue;
                }

                List<Message> history = await msgRepo.GetChatHistoryAsync(myId, receiverId);

                var serHistory = Deser.SerJson(history);

                var netPack = new NetworkPacket(PacketType.ServerResponse, serHistory);
                netPack.RequestId = msg.RequestId;
                var finalPack = Deser.SerJson(netPack);

                await connection.SendAsync(finalPack);
            }
            else if (msg != null && msg.Type == PacketType.MessageDelivered)
            {
                Console.WriteLine($"[DEBUG] Распарсил пакет. Type в цифрах: {(int)msg.Type}. Type в тексте: {msg.Type}");
                var splitingResult = msg.PayLoad.Split("|");
                if (splitingResult.Length == 2)
                {
                    var msgId = splitingResult[0];
                    var originalReceiverId = Guid.Parse(splitingResult[1]);

                    await msgRepo.UpdateMessageStatusAsync(msgId, MessageStatus.Delivered);
                    var final = Deser.SerJson(msg);
                    ClientConnection target = null;
                    _clients.TryGetValue(originalReceiverId, out target);
                    if (target != null && target.Client.Connected)
                    {
                        await target.SendAsync(final);
                    }
                }
            }
            else if (msg != null && msg.Type == PacketType.GetPublicKey)
            {
                Console.WriteLine($"Распарсил пакет. Type в цифрах: {(int)msg.Type}. Type в тексте: {msg.Type}");
                var id = Guid.Parse(msg.PayLoad);
                var key = await repo.GetPublicKeyAsync(id);

                string answerToSend = string.Join("|", id, key);
                var send = new NetworkPacket(PacketType.ServerResponse, answerToSend);
                send.RequestId = msg.RequestId;
                var serSend = Deser.SerJson(send);
                await connection.SendAsync(serSend);
            }
            else if (msg != null && msg.Type == PacketType.UpdatePublicKey)
            {
                bool validKey = false;
                try
                {
                    byte[] key = Convert.FromBase64String(msg.PayLoad ?? "");
                    validKey = key.Length >= 32 && key.Length <= 8192;
                }
                catch (FormatException)
                {
                    validKey = false;
                }

                if (!validKey)
                {
                    var invalid = new NetworkPacket(PacketType.ServerResponse, "ERROR|INVALID_PAYLOAD");
                    invalid.RequestId = msg.RequestId;
                    await connection.SendAsync(Deser.SerJson(invalid));
                    continue;
                }

                await repo.UpdatePublicKeyAsync(assignedId, msg.PayLoad!);
                var updated = new NetworkPacket(PacketType.ServerResponse, "OK");
                updated.RequestId = msg.RequestId;
                await connection.SendAsync(Deser.SerJson(updated));
            }
            else if (msg != null && msg.Type == PacketType.RequestUploadUrl)
            {
                Console.WriteLine($"Распарсил пакет. Type в цифрах: {(int)msg.Type}. Type в тексте: {msg.Type}");
                Console.WriteLine("Запрос на получение url получен");
                var url = await _minio.GenerateUploadUrl(msg.PayLoad, serverConf);
                Console.WriteLine($"url сгенерирован! {url}");
                var send = new NetworkPacket(PacketType.ServerResponse, url.ToString());
                send.RequestId = msg.RequestId;
                Console.WriteLine("networkpacket сделан!");
                var desering = Deser.SerJson(send);
                Console.WriteLine("networkpacket сериализован");
                await connection.SendAsync(desering);
                Console.WriteLine("ОТВЕТ ОТПРАВЛЕН!");
            }
            else if (msg != null && msg.Type == PacketType.RequestDownloadUrl)
            {
                Console.WriteLine($"[DEBUG] Распарсил пакет. Type в цифрах: {(int)msg.Type}. Type в тексте: {msg.Type}");
                var url = await _minio.GetDownloadUrl(msg.PayLoad, serverConf);
                Console.WriteLine($"url сгенерирован! {url}");
                var send = new NetworkPacket(PacketType.ServerResponse, url.ToString());
                send.RequestId = msg.RequestId;
                var sering = Deser.SerJson(send);
                await connection.SendAsync(sering);
                Console.WriteLine("ОТВЕТ ОТПРАВЛЕН!");
            }
            else if (msg != null && msg.Type == PacketType.CreateGroup)
            {
                Console.WriteLine($"[DEBUG] Распарсил пакет. Type в цифрах: {(int)msg.Type}. Type в тексте: {msg.Type}");
                var deserializing = Deser.DeserJson<CreateGroupPayload>(msg.PayLoad);
                var members = deserializing.MemberIds ?? new List<Guid>();
                if (!members.Contains(assignedId))
                {
                    members.Add(assignedId);
                }
                var group = new GroupChat() { Id = Guid.NewGuid(), Name = deserializing.GroupName, OwnerId = assignedId, Members = members };
                Console.WriteLine($"Группа создана! Ее внутренности для дебага: {group}");
                _activeGroups.TryAdd(group.Id, group);
                try
                {
                    await groupsRepo.CreateGroup(group, DateTime.Now);
                }
                catch (Exception dbEx)
                {
                    Console.WriteLine($"[Server] Ошибка записи группы в БД: {dbEx}");
                }
                var ser = Deser.SerJson(group);
                var answering = new NetworkPacket(PacketType.ServerResponse, ser);
                answering.RequestId = msg.RequestId;
                var serAnswer = Deser.SerJson(answering);
                await connection.SendAsync(serAnswer);

            }
            else if (msg != null && msg.Type == PacketType.GetMyGroups)
            {
                var requestedId = Guid.Parse(msg.PayLoad);
                if (requestedId != assignedId)
                {
                    Console.WriteLine($"Отправитель {assignedId} пытается получить доступ к чужому.");
                    var alert = new NetworkPacket(PacketType.ServerResponse, "ERROR|FORBIDDEN");
                    alert.RequestId = msg.RequestId;
                    await connection.SendAsync(Deser.SerJson(alert));
                    continue;
                }
                var myGroups = await groupsRepo.GetByMemberAsync(requestedId);
                var serGroups = Deser.SerJson(myGroups);
                var answer = new NetworkPacket(PacketType.ServerResponse, serGroups);
                answer.RequestId = msg.RequestId;
                await connection.SendAsync(Deser.SerJson(answer));
            }
            else if (msg != null && msg.Type == PacketType.SendingGroupKey)
            {
                GroupKeyPayload? payload;
                try
                {
                    payload = Deser.DeserJson<GroupKeyPayload>(msg.PayLoad);
                }
                catch (JsonException)
                {
                    Console.WriteLine($"[SECURITY] {assignedId}: SendingGroupKey с мусорным payload. Пакет отброшен.");
                    continue;
                }
                if (payload == null || payload.SenderId != assignedId)
                {
                    Console.WriteLine($"[SECURITY] {assignedId}: SendingGroupKey с чужим/невалидным SenderId. Пакет отброшен.");
                    continue;
                }
                if (_activeGroups.TryGetValue(payload.GroupId, out var keyGroup)
                    && keyGroup.Members.Contains(assignedId)
                    && keyGroup.Members.Contains(payload.TargetUserId))
                {
                    if (_clients.TryGetValue(payload.TargetUserId, out var targetConn))
                    {
                        if (targetConn.Client.Connected)
                        {
                            var finalJson = Deser.SerJson(msg);
                            await targetConn.SendAsync(finalJson);
                        }
                    }
                }
                else
                {
                    Console.WriteLine($"{assignedId}: SendingGroupKey вне своей группы ({payload.GroupId}). Пакет отброшен.");
                }
            }
            else if (msg != null && msg.Type == PacketType.GroupMessage)
            {
                GroupMessagePayload? deseredPayload;
                try
                {
                    deseredPayload = Deser.DeserJson<GroupMessagePayload>(msg.PayLoad);
                }
                catch (JsonException)
                {
                    Console.WriteLine($"{assignedId}: GroupMessage с мусорным payload. Пакет отброшен.");
                    continue;
                }
                if (deseredPayload == null || deseredPayload.SenderId != assignedId)
                {
                    Console.WriteLine($"{assignedId}: GroupMessage с чужим SenderId. Пакет отброшен.");
                    continue;
                }
                if (_activeGroups.TryGetValue(deseredPayload.GroupId, out var group) && group.Members.Contains(assignedId))
                {
                    var sering = Deser.SerJson(msg);
                    foreach (var memberId in group.Members)
                    {
                        if (memberId == deseredPayload.SenderId) continue;
                        if (_clients.TryGetValue(memberId, out var conn) && conn.Client.Connected)
                        {
                            await conn.SendAsync(sering);
                        }
                    }
                    await msgRepo.SaveGroupMessageAsync(deseredPayload);
                }
                else
                {
                    Console.WriteLine($"[SECURITY] {assignedId} не состоит в группе {deseredPayload.GroupId} (или группа не существует). Пакет отброшен.");
                    continue;
                }

            }
            else if (msg != null && msg.Type == PacketType.GetGroupHistory)
            {
                var groupId = Guid.Parse(msg.PayLoad);
                if (_activeGroups.TryGetValue(groupId, out var group) && group.Members.Contains(assignedId))
                {
                    var history = await msgRepo.GetGroupHistoryAsync(groupId);
                    var ser = Deser.SerJson(history);
                    var answer = new NetworkPacket(PacketType.ServerResponse, ser);
                    answer.RequestId = msg.RequestId;
                    var finalAnswer = Deser.SerJson(answer);
                    await connection.SendAsync(finalAnswer);
                }
            }
            else if (msg != null && msg.Type == PacketType.GetTurnCredentials)
            {
                var turnDto = TurnCredentialIssuer.Issue(assignedId, TurnSharedSecret, TurnServerUrl);
                var answer = new NetworkPacket(PacketType.ServerResponse, Deser.SerJson(turnDto));
                answer.RequestId = msg.RequestId;
                await connection.SendAsync(Deser.SerJson(answer));
            }
            else if (msg != null && (msg.Type == PacketType.CallOffer || msg.Type == PacketType.CallAnswer
                || msg.Type == PacketType.IceCandidate || msg.Type == PacketType.CallHangup))
            {
                CallSignalPayload? desering;
                try
                {
                    desering = Deser.DeserJson<CallSignalPayload?>(msg.PayLoad);
                }
                catch
                {
                    Console.WriteLine($"[SECURITY] {assignedId}: мусорный payload пакета. Пакет отброшен.");
                    continue;
                }
                if (desering == null || desering.SenderId != assignedId)
                {
                    var alert = new NetworkPacket(PacketType.ServerResponse, "ERROR|FORBIDDEN");
                    alert.RequestId = msg.RequestId;
                    var ser = Deser.SerJson(alert);
                    await connection.SendAsync(ser);
                    continue;
                }
                if (_clients.TryGetValue(desering.TargetUserId, out var target) && target != null && target.Client.Connected)
                {
                    var ser = Deser.SerJson(msg);
                    await target.SendAsync(ser);
                }
                else if (msg.Type == PacketType.CallOffer)
                {
                    desering.SenderId = desering.TargetUserId;
                    desering.TargetUserId = assignedId;
                    desering.Data = "USER_OFFLINE";
                    var ser = Deser.SerJson(desering);
                    var hungUp = new NetworkPacket(PacketType.CallHangup, ser);
                    hungUp.RequestId = msg.RequestId;
                    var final = Deser.SerJson(hungUp);
                    await connection.SendAsync(final);
                }
            }



        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Server] Ошибка обработки клиента: {ex}");
            if (assignedId != Guid.Empty)
            {
                _clients.TryRemove(assignedId, out _);
            }
            if (client.Connected)
            {
                await Task.Delay(1000);
                client.Dispose();
            }
            Console.WriteLine($"[Server] Клиент {assignedId} отключился");
            return;
        }

    }

    if (assignedId != Guid.Empty)
    {
        _clients.TryRemove(assignedId, out _);
    }
    client.Close();
}
async Task SendPrivateMessage(Message msg, string rawJson)
{

    ClientConnection targetConnection = null;
    _clients.TryGetValue(msg.ReceiverID, out targetConnection);
    if (targetConnection != null && targetConnection.Client.Connected)
    {
        try
        {
            await targetConnection.SendAsync(rawJson);
            Console.WriteLine($"Сообщение отправлено. {msg.ReceiverID}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Ошибка доставки сообщения: {msg.ReceiverID} >> {ex.Message}");

            _clients.TryRemove(msg.ReceiverID, out _);
        }
    }
}





