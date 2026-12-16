using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using CryptoChat;

internal sealed class ChatClient(ChatRelay relay, ClientStore store, CancellationToken stopping)
{
    public const int MaxTextCharacters = 65_536;
    public const int MaxTextBytes = MaxTextCharacters * 4;
    public const string FileTooLarge = "Размер файла превышает 8 ГиБ.";
    public const string TextTooLong = "Текст или подпись превышают 65 536 символов.";

    private static readonly UTF8Encoding utf8 = new(false, true);

    private readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim sending = new(1, 1);
    private readonly SemaphoreSlim receiving = new(1, 1);
    private readonly ConcurrentDictionary<(string Login, Guid Room), byte> paused = new();
    private readonly Dictionary<(string Login, Guid Room, Guid Message), PendingMessage> pending = new();
    private readonly Dictionary<(string Login, Guid Room, Guid Message), PendingAttachment> attachments = new();
    private readonly HashSet<(string Login, Guid Room, Guid Message)> discarded = new();
    private readonly ConcurrentDictionary<(string Login, Guid Room), MessageCrypto> crypto = new();
    private Session? session;
    private HostedTransfer? outgoing;
    private TransferProgress sent = new("Ожидание", 0, 0);
    private TransferProgress received = new("Ожидание", 0, 0);

    public string? Login => Volatile.Read(ref session)?.Login;
    public Guid? ActiveSend => Volatile.Read(ref outgoing)?.Id;
    public TransferProgress SendProgress => Volatile.Read(ref sent);
    public TransferProgress ReceiveProgress => Volatile.Read(ref received);
    public ClientStore Store => store;

    public Task RegisterAsync(Credentials credentials, CancellationToken token) =>
        relay.RequestAsync<object>(HttpMethod.Post, "/auth/register", null, credentials, token);

    public async Task<UserName> SignInAsync(Credentials credentials, CancellationToken token)
    {
        if (Login is not null) throw new ClientError(409, "Сначала выйди из текущего аккаунта.");
        var response = await relay.RequestAsync<LoginResponse>(HttpMethod.Post, "/auth/login", null,
            credentials, token) ?? throw new ClientError(502, "Сервер не вернул токен.");
        var user = await relay.RequestAsync<UserName>(HttpMethod.Get, "/auth/me", response.AccessToken,
            null, token) ?? throw new ClientError(502, "Сервер не вернул логин.");
        Volatile.Write(ref session, new Session(user.Login, response.AccessToken));
        return user;
    }

    public async Task SignOutAsync()
    {
        var current = Interlocked.Exchange(ref session, null);
        CancelSend();
        await sending.WaitAsync();
        try
        {
            await receiving.WaitAsync();
            try
            {
                pending.Clear();
                foreach (var file in attachments.Values) DeleteTemporary(file.Path);
                attachments.Clear();
                discarded.Clear();
                paused.Clear();
                crypto.Clear();
                Volatile.Write(ref sent, new("Ожидание", 0, 0));
                Volatile.Write(ref received, new("Ожидание", 0, 0));
            }
            finally { receiving.Release(); }
        }
        finally { sending.Release(); }

        if (current is null) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var rooms = await relay.RequestAsync<RoomInfo[]>(HttpMethod.Get, "/rooms", current.Token,
                null, timeout.Token) ?? [];
            foreach (var room in rooms.Where(room => !room.Closed && room.IsOnline(current.Login)))
                await relay.RequestAsync<object>(HttpMethod.Delete, $"/rooms/{room.Id}/connection",
                    current.Token, null, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or ClientError or OperationCanceledException) { }
    }

    public Task<T?> RequestAsync<T>(HttpMethod method, string path, object? body,
        CancellationToken token) where T : class =>
        relay.RequestAsync<T>(method, path, Current().Token, body, token);

    public async Task<RoomInfo> OpenAsync(StartChat request, CancellationToken token)
    {
        var current = Current();
        var exchange = new DiffieHellman();
        var input = new OpenRoom(request.Peer, request.Settings, exchange.PublicKey,
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var room = await relay.RequestAsync<RoomInfo>(HttpMethod.Post, "/rooms", current.Token, input, token)
            ?? throw new ClientError(502, "Сервер не вернул данные чата.");
        store.AddRoomKey(current.Login, room.Id, exchange.ExportPrivateKey());
        return room;
    }

    public async Task<RoomInfo> JoinAsync(Guid id, CancellationToken token)
    {
        var current = Current();
        var room = await RoomAsync(current, id, token);
        if (room.Closed) throw new ClientError(409, "Чат закрыт.");
        byte[]? key = store.RoomKey(current.Login, id);
        if (key is null)
        {
            if (room.Alice == current.Login || room.BobPublicKey is not null)
                throw new ClientError(409, "Локальный ключ этого чата недоступен. Создай новый чат.");
            store.AddRoomKey(current.Login, id, new DiffieHellman().ExportPrivateKey());
            key = store.RoomKey(current.Login, id)!;
        }

        var exchange = new DiffieHellman(key);
        return await relay.RequestAsync<RoomInfo>(HttpMethod.Put, $"/rooms/{id}/connection",
            current.Token, new JoinRoom(exchange.PublicKey), token)
            ?? throw new ClientError(502, "Сервер не вернул данные чата.");
    }

    public async Task SendAsync(Guid roomId, string kind, string name, string mime,
        PipeReader body, int captionLength, Guid transferId, CancellationToken requestToken)
    {
        var current = Current();
        if (!await sending.WaitAsync(0, requestToken)) throw new ClientError(409, "Отправка уже выполняется.");
        using var transfer = new HostedTransfer(transferId, stopping);
        Volatile.Write(ref outgoing, transfer);
        var token = transfer.Token;
        using var upload = CancellationTokenSource.CreateLinkedTokenSource(token, requestToken);
        var uploadToken = upload.Token;
        Guid id = Guid.NewGuid();
        MessageCrypto? cipher = null;
        bool attachment = kind == "file";
        string? temporary = null;
        bool saved = false;
        bool inputRead = false;
        bool startedPublishing = false;
        int published = 0;
        int count = 0;
        try
        {
            Volatile.Write(ref sent, new("Подготовка", 0, 0));
            string? caption = null;
            if (captionLength > 0)
            {
                var captionBytes = new byte[captionLength];
                int offset = 0;
                while (offset < captionBytes.Length)
                {
                    int read = await ReadUploadAsync(body, captionBytes.AsMemory(offset), uploadToken);
                    if (read == 0)
                        throw new ClientError(400, "Тело запроса короче указанной длины подписи.");
                    offset += read;
                }
                caption = DecodeText(captionBytes);
            }

            byte[] initial;
            if (attachment)
            {
                temporary = store.TemporaryAttachment();
                long length;
                await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 65536, useAsync: true))
                {
                    length = await CopyWithLimitAsync(body, file, EncryptedFragment.MaxAttachmentBytes, FileTooLarge, uploadToken);
                }
                inputRead = true;
                Volatile.Write(ref sent, new("Подготовка к отправке", 0, 0));

                var header = new AttachmentHeader(name, mime, caption, length);
                initial = JsonSerializer.SerializeToUtf8Bytes(header, json);
                if (initial.Length > EncryptedFragment.AttachmentHeaderSize)
                    throw new ClientError(413, "Описание вложения слишком большое.");

                count = (int)EncryptedFragment.AttachmentPartCount(length);
                store.SaveAttachment(current.Login, roomId, id, true, header, temporary);
                temporary = null;
            }
            else
            {
                using var input = new MemoryStream();
                await CopyWithLimitAsync(body, input, MaxTextBytes, TextTooLong, uploadToken);
                inputRead = true;
                Volatile.Write(ref sent, new("Подготовка к отправке", 0, 0));
                byte[] textBytes = input.ToArray();
                DecodeText(textBytes);
                var content = new ChatContent(kind, name, mime, textBytes);
                initial = JsonSerializer.SerializeToUtf8Bytes(content, json);
                count = (initial.Length - 1) / EncryptedFragment.PartSize + 1;
                store.SaveText(current.Login, roomId, id, true, content.Data);
            }
            saved = true;

            var room = await RoomAsync(current, roomId, token);
            if (!room.Ready) throw new ClientError(409, "Оба участника должны быть подключены.");
            cipher = Crypto(current, room);

            if (attachment)
            {
                var file = store.OpenAttachment(current.Login, roomId, id, true)
                    ?? throw new ClientError(404, "Локальный файл не найден.");
                await using var stream = file.Content;
                await PublishAsync(await cipher.EncryptAsync(id, 0, count, initial, token, attachment: true));

                const int ParallelParts = 4;
                for (int first = 1; first < count; )
                {
                    int batchSize = Math.Min(ParallelParts, count - first);
                    var batch = new byte[batchSize][];
                    Volatile.Write(ref sent, new("Шифрование", first, count));
                    for (int offset = 0; offset < batchSize; offset++)
                    {
                        byte[] part = new byte[(int)Math.Min(EncryptedFragment.AttachmentPartSize,
                            stream.Length - stream.Position)];
                        await stream.ReadExactlyAsync(part, token);
                        batch[offset] = part;
                    }
                    var encoded = await Task.WhenAll(batch.Select((part, offset) =>
                        cipher.EncryptAsync(id, first + offset, count, part, token, attachment: true)));
                    foreach (var part in encoded)
                        await PublishAsync(part);
                    first += batchSize;
                }
            }
            else
            {
                var parts = new EncryptedFragment[count];
                int prepared = 0;
                Volatile.Write(ref sent, new("Шифрование", 0, count));
                await Parallel.ForEachAsync(Enumerable.Range(0, count), token, async (index, ct) =>
                {
                    int offset = index * EncryptedFragment.PartSize;
                    byte[] part = initial.AsSpan(offset,
                        Math.Min(initial.Length - offset, EncryptedFragment.PartSize)).ToArray();
                    parts[index] = await cipher.EncryptAsync(id, index, count, part, ct);
                    lock (parts)
                        Volatile.Write(ref sent, new("Шифрование", ++prepared, count));
                });
                foreach (var part in parts) await PublishAsync(part);
            }

            Volatile.Write(ref sent, new("Отправлено", count, count));
        }
        catch (Exception ex)
        {
            bool stoppedByPeer = ex is ClientError { Status: 410 };
            bool uploadInterrupted = !inputRead && (requestToken.IsCancellationRequested ||
                ex is BadHttpRequestException { StatusCode: 400 });
            bool cancelled = stoppedByPeer || uploadInterrupted ||
                ex is OperationCanceledException && token.IsCancellationRequested;
            if (saved)
                store.SetDelivery(current.Login, roomId, id, true,
                    cancelled ? DeliveryStates.Undelivered : DeliveryStates.Error);
            string stage = stoppedByPeer ? "Отменено получателем"
                : uploadInterrupted ? "Загрузка прервана"
                : cancelled ? "Отменено" : "Ошибка отправки";
            Volatile.Write(ref sent, new(stage, 0, 0));
            if (!stoppedByPeer && startedPublishing && published < count && cipher is not null)
                await TryAbortAsync(current, roomId, id, cipher, attachment);
            throw;
        }
        finally
        {
            if (temporary is not null) DeleteTemporary(temporary);
            Volatile.Write(ref outgoing, null);
            sending.Release();
        }

        async Task PublishAsync(EncryptedFragment part)
        {
            token.ThrowIfCancellationRequested();
            startedPublishing = true;
            Volatile.Write(ref sent, new("Передача", published, count));
            var publishToken = part.Index == count - 1 ? stopping : token;
            await relay.RequestAsync<object>(HttpMethod.Post, $"/rooms/{roomId}/messages", current.Token,
                part, publishToken);
            Volatile.Write(ref sent, new("Передача", ++published, count));
        }
    }

    private static async Task<long> CopyWithLimitAsync(PipeReader source, Stream destination, long maxBytes,
        string errorMessage, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        long bytesCopied = 0;
        while (true)
        {
            int bytesToRead = (int)Math.Min(buffer.Length, maxBytes - bytesCopied + 1);
            int bytesRead = await ReadUploadAsync(source, buffer.AsMemory(0, bytesToRead), token);
            if (bytesRead == 0)
                return bytesCopied;
            if (bytesRead > maxBytes - bytesCopied)
                throw new ClientError(413, errorMessage);

            await destination.WriteAsync(buffer.AsMemory(0, bytesRead), token);
            bytesCopied += bytesRead;
        }
    }

    private static async ValueTask<int> ReadUploadAsync(PipeReader source, Memory<byte> destination,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var cancellation = token.UnsafeRegister(static state =>
        {
            try { ((PipeReader)state!).CancelPendingRead(); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }, source);

        while (true)
        {
            var result = await source.ReadAsync();
            var buffer = result.Buffer;
            var consumed = buffer.Start;
            try
            {
                if (result.IsCanceled)
                    throw new OperationCanceledException(token);
                token.ThrowIfCancellationRequested();

                int bytesRead = (int)Math.Min(buffer.Length, destination.Length);
                if (bytesRead > 0)
                {
                    buffer.Slice(0, bytesRead).CopyTo(destination.Span);
                    consumed = buffer.GetPosition(bytesRead);
                    return bytesRead;
                }
                if (result.IsCompleted)
                    return 0;
            }
            finally { source.AdvanceTo(consumed); }
        }
    }

    private static string DecodeText(byte[] bytes)
    {
        string text;
        try
        {
            text = utf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new ClientError(400, "Текст должен быть в кодировке UTF-8.");
        }

        int characters = 0;
        foreach (var character in text.EnumerateRunes())
        {
            if (++characters > MaxTextCharacters)
                throw new ClientError(413, TextTooLong);
        }

        return text;
    }

    public bool IsReceivePaused(Guid room) =>
        Login is string login && paused.ContainsKey((login, room));

    public async Task<ReceiveResult> ReceiveAsync(Guid roomId, CancellationToken requestToken)
    {
        var current = Current();
        if (!await receiving.WaitAsync(0, requestToken))
            return new(false, false);

        try
        {
            if (paused.ContainsKey((current.Login, roomId)))
                return new(false, false);

            var room = await RoomAsync(current, roomId, stopping);
            foreach (Guid messageId in store.PendingReceipts(current.Login, roomId))
                await ReportDeliveryAsync(current, roomId, messageId, DeliveryStates.Delivered);
            if (room.Closed || !room.IsOnline(current.Login))
                return new(false, false);

            FragmentDelivery? delivery;
            using (var request = CancellationTokenSource.CreateLinkedTokenSource(stopping))
            {
                request.CancelAfter(TimeSpan.FromSeconds(35));
                delivery = await relay.RequestAsync<FragmentDelivery>(HttpMethod.Post,
                    $"/rooms/{roomId}/messages/receive", current.Token, null, request.Token);
            }
            if (delivery is null)
                return new(false, false);

            ReceiveResult result;
            try
            {
                result = await ProcessFragmentAsync(current, room, delivery.Fragment, stopping);
            }
            catch (Exception ex) when (ex is ClientError or JsonException or FormatException or IOException
                or Microsoft.Data.Sqlite.SqliteException)
            {
                var key = (current.Login, roomId, delivery.Fragment.MessageId);
                Abandon(key);
                await ReportDeliveryAsync(current, roomId, key.MessageId, DeliveryStates.Error);
                Volatile.Write(ref received, new("Ошибка получения", 0, 0));
                await ConfirmFragmentAsync(current, roomId, delivery.Receipt);
                throw;
            }

            await ConfirmFragmentAsync(current, roomId, delivery.Receipt);
            return result;
        }
        finally { receiving.Release(); }
    }

    private async Task<ReceiveResult> ProcessFragmentAsync(Session current, RoomInfo room,
        EncryptedFragment part, CancellationToken token)
    {
        Guid roomId = room.Id;
        var key = (current.Login, roomId, part.MessageId);
        if (discarded.Contains(key) || store.Received(current.Login, roomId, part.MessageId))
            return new(false, true);

        var cipher = Crypto(current, room);
        cipher.Verify(part);
        if (part.Count == 0)
        {
            Abandon(key);
            await ReportDeliveryAsync(current, roomId, part.MessageId, DeliveryStates.Undelivered);
            Volatile.Write(ref received, new("Отправитель отменил передачу", 0, 0));
            return new(false, true);
        }

        if (part.Attachment)
        {
            bool completed = await ReceiveAttachmentAsync(key, part, cipher, token);
            if (completed) await ReportDeliveryAsync(current, roomId, part.MessageId, DeliveryStates.Delivered);
            return new(completed, true);
        }

        if (!pending.TryGetValue(key, out var assembly))
            pending[key] = assembly = new PendingMessage(part.Count);
        if (part.Count != assembly.Count || part.Index < 0 || part.Index >= assembly.Count)
            throw new ClientError(422, "Фрагменты сообщения несовместимы.");
        assembly.Parts.TryAdd(part.Index, part);
        Volatile.Write(ref received, new("Получение", assembly.Parts.Count, assembly.Count));
        if (assembly.Parts.Count != assembly.Count) return new(false, true);

        var chunks = new byte[assembly.Count][];
        int decoded = 0;
        Volatile.Write(ref received, new("Расшифрование", 0, assembly.Count));
        await Parallel.ForEachAsync(assembly.Parts.Values, token, async (fragment, ct) =>
        {
            chunks[fragment.Index] = await cipher.DecryptAsync(fragment, ct);
            lock (chunks)
                Volatile.Write(ref received, new("Расшифрование", ++decoded, chunks.Length));
        });
        using var content = new MemoryStream();
        foreach (var chunk in chunks) await content.WriteAsync(chunk, token);
        content.Position = 0;
        var message = await JsonSerializer.DeserializeAsync<ChatContent>(content, json, token)
            ?? throw new ClientError(422, "Не удалось восстановить сообщение.");
        if (message.Kind is not ("text" or "file") || message.Data is null ||
            message.Name is null || message.Mime is null)
            throw new ClientError(422, "Некорректный формат сообщения.");
        token.ThrowIfCancellationRequested();
        await SaveReceivedMessageAsync(key, message, token);
        pending.Remove(key);
        await ReportDeliveryAsync(current, roomId, part.MessageId, DeliveryStates.Delivered);
        Volatile.Write(ref received, new("Получено", chunks.Length, chunks.Length));
        return new(true, true);
    }

    private async Task ConfirmFragmentAsync(Session current, Guid room, Guid receipt)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await relay.RequestAsync<object>(HttpMethod.Put, $"/rooms/{room}/messages/receive/{receipt}",
                current.Token, null, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or ClientError or OperationCanceledException)
        {
            // Следующий опрос повторно получит часть, если сервер не принял подтверждение.
        }
    }

    private async Task SaveReceivedMessageAsync((string Login, Guid Room, Guid Message) key,
        ChatContent message, CancellationToken token)
    {
        if (message.Kind == "text")
        {
            store.SaveText(key.Login, key.Room, key.Message, false, message.Data);
            return;
        }

        string path = store.TemporaryAttachment();
        try
        {
            await File.WriteAllBytesAsync(path, message.Data, token);
            token.ThrowIfCancellationRequested();
            var header = new AttachmentHeader(message.Name, message.Mime, message.Caption, message.Data.LongLength);
            store.SaveAttachment(key.Login, key.Room, key.Message, false, header, path);
        }
        finally { DeleteTemporary(path); }
    }

    private async Task<bool> ReceiveAttachmentAsync((string Login, Guid Room, Guid Message) key,
        EncryptedFragment part, MessageCrypto cipher, CancellationToken token)
    {
        if (part.Index == 0 && !attachments.ContainsKey(key))
        {
            byte[] bytes = await cipher.DecryptAsync(part, token);
            var header = JsonSerializer.Deserialize<AttachmentHeader>(bytes, json)
                ?? throw new ClientError(422, "Не удалось прочитать описание файла.");
            if (header.Name is null || header.Mime is null || header.Length < 0 ||
                EncryptedFragment.AttachmentPartCount(header.Length) != part.Count)
                throw new ClientError(422, "Некорректное описание файла.");
            if (header.Length > EncryptedFragment.MaxAttachmentBytes)
                throw new ClientError(413, FileTooLarge);

            string path = store.TemporaryAttachment();
            using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            attachments.Add(key, new PendingAttachment(header, path));
        }
        else
        {
            if (!attachments.TryGetValue(key, out var receivingFile))
                throw new ClientError(422, "Не получена первая часть файла.");
            if (part.Index < receivingFile.NextIndex) return false;
            long left = receivingFile.Header.Length - receivingFile.Written;
            if (part.Index != receivingFile.NextIndex ||
                EncryptedFragment.AttachmentPartCount(receivingFile.Header.Length) != part.Count ||
                part.PlainLength != Math.Min(EncryptedFragment.AttachmentPartSize, left))
                throw new ClientError(422, "Нарушена последовательность частей файла.");

            Volatile.Write(ref received, new("Расшифрование", part.Index, part.Count));
            byte[] bytes = await cipher.DecryptAsync(part, token);
            await using (var stream = new FileStream(receivingFile.Path, FileMode.Append, FileAccess.Write,
                FileShare.None, 65536, useAsync: true))
            {
                await stream.WriteAsync(bytes, token);
            }
            receivingFile.Written += bytes.Length;
            receivingFile.NextIndex++;
        }

        var file = attachments[key];
        Volatile.Write(ref received, new("Получение", file.NextIndex, part.Count));
        if (file.NextIndex < part.Count) return false;

        token.ThrowIfCancellationRequested();
        store.SaveAttachment(key.Login, key.Room, key.Message, false, file.Header, file.Path);
        attachments.Remove(key);
        Volatile.Write(ref received, new("Получено", part.Count, part.Count));
        return true;
    }

    public void CancelSend(Guid? transferId = null)
    {
        var transfer = Volatile.Read(ref outgoing);
        if (transfer is not null && (transferId is null || transfer.Id == transferId))
            transfer.Cancel();
    }

    public async Task CancelReceiveAsync(Guid room)
    {
        var current = Current();
        await receiving.WaitAsync(stopping);
        try
        {
            var unfinished = pending.Keys.Concat(attachments.Keys).Distinct()
                .Where(key => key.Login == current.Login && key.Room == room).ToArray();
            foreach (var key in unfinished)
            {
                Abandon(key);
                await ReportDeliveryAsync(current, room, key.Message, DeliveryStates.Undelivered);
            }

            if (unfinished.Length > 0)
                Volatile.Write(ref received, new("Текущий приём отменён", 0, 0));
        }
        finally { receiving.Release(); }
    }

    public void PauseReceive(Guid room)
    {
        var current = Current();
        paused.TryAdd((current.Login, room), 0);
    }

    public async Task ResumeReceiveAsync(Guid room)
    {
        var current = Current();
        await receiving.WaitAsync(stopping);
        try
        {
            if (paused.TryRemove((current.Login, room), out _))
                Volatile.Write(ref received, new("Ожидание", 0, 0));
        }
        finally { receiving.Release(); }
    }

    public async Task<MessageInfo[]> HistoryAsync(Guid room, CancellationToken token)
    {
        var current = Current();
        var history = store.History(current.Login, room);
        var waiting = history.Where(item => item.Outgoing && item.Delivery == DeliveryStates.Pending)
            .Select(item => item.Id).ToHashSet();
        if (waiting.Count == 0) return history;

        DeliveryUpdate[] updates;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            updates = await relay.RequestAsync<DeliveryUpdate[]>(HttpMethod.Get, $"/rooms/{room}/delivery",
                current.Token, null, timeout.Token) ?? [];
        }
        catch (Exception ex) when (ex is HttpRequestException or ClientError or OperationCanceledException)
        {
            return history;
        }

        foreach (var update in updates)
        {
            if (waiting.Contains(update.MessageId) && DeliveryStates.IsFinal(update.Status))
                store.SetDelivery(current.Login, room, update.MessageId, true, update.Status);
        }
        return store.History(current.Login, room);
    }

    private async Task ReportDeliveryAsync(Session current, Guid room, Guid message, string status)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await relay.RequestAsync<object>(HttpMethod.Put, $"/rooms/{room}/delivery/{message}",
                current.Token, new DeliveryReceipt(status), timeout.Token);
            if (status == DeliveryStates.Delivered)
                store.SetDelivery(current.Login, room, message, false, status);
        }
        catch (Exception ex) when (ex is HttpRequestException or ClientError or OperationCanceledException) { }
    }

    private void Abandon((string Login, Guid Room, Guid Message) key)
    {
        pending.Remove(key);
        if (attachments.Remove(key, out var file)) DeleteTemporary(file.Path);
        discarded.Add(key);
    }

    private async Task TryAbortAsync(Session current, Guid room, Guid id, MessageCrypto cipher, bool attachment)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var part = await cipher.EncryptAsync(id, 0, 0, [], timeout.Token, attachment);
            await relay.RequestAsync<object>(HttpMethod.Post, $"/rooms/{room}/messages", current.Token,
                part, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or ClientError or OperationCanceledException) { }
    }

    private static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class PendingAttachment(AttachmentHeader header, string path)
    {
        public AttachmentHeader Header { get; } = header;
        public string Path { get; } = path;
        public int NextIndex { get; set; } = 1;
        public long Written { get; set; }
    }

    private MessageCrypto Crypto(Session current, RoomInfo room) =>
        crypto.GetOrAdd((current.Login, room.Id), _ =>
        {
            byte[] key = store.RoomKey(current.Login, room.Id)
                ?? throw new ClientError(409, "Локальный ключ комнаты отсутствует.");
            return new MessageCrypto(room, new DiffieHellman(key), current.Login);
        });

    private async Task<RoomInfo> RoomAsync(Session current, Guid room, CancellationToken token) =>
        await relay.RequestAsync<RoomInfo>(HttpMethod.Get, $"/rooms/{room}", current.Token, null, token)
        ?? throw new ClientError(502, "Сервер не вернул данные чата.");

    private Session Current() => Volatile.Read(ref session) ?? throw new ClientError(401, "Сначала войди.");

    private sealed record Session(string Login, string Token);
    private sealed record LoginResponse(string AccessToken);
    private sealed record PendingMessage(int Count)
    {
        public Dictionary<int, EncryptedFragment> Parts { get; } = new();
    }

    private sealed class HostedTransfer(Guid id, CancellationToken stopping) : IDisposable
    {
        private readonly CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        public Guid Id { get; } = id;
        public CancellationToken Token => source.Token;

        public void Cancel()
        {
            lock (source)
            {
                try { source.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        public void Dispose()
        {
            lock (source) source.Dispose();
        }
    }
}

internal sealed record ReceiveResult(bool Changed, bool HasFragment);
internal sealed record TransferProgress(string Stage, int Done, int Total);
internal sealed record StartChat(string Peer, ChatSettings Settings);
