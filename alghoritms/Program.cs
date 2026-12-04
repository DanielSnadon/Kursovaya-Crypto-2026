// Currently that file used to test new features...

using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CryptoLab1;

using System.Net;

using System.Net.Http;
using System.Net.Http.Json;

// Camellia & RC5 & DiffieHellman & Server tests

await CheckCipher(new Rc5(), new Rc5());
await CheckCipher(new Camellia(), new Camellia());

static async Task CheckCipher(IBlockCipher sender, IBlockCipher receiver)
{
    var alice = new DiffieHellman();
    var bob = new DiffieHellman();

    using var http = new HttpClient
    {
        BaseAddress = new Uri("http://127.0.0.1:6767")
    };

    byte[] salt = RandomNumberGenerator.GetBytes(32);
    byte[] info = Encoding.UTF8.GetBytes("Kursovaya-Crypto/v1/session-key");

    using var created = await http.PostAsJsonAsync("/rooms", new
    {
        AlicePublicKey = alice.PublicKey,
        Salt = salt
    });
    created.EnsureSuccessStatusCode();

    Guid roomId = await created.Content.ReadFromJsonAsync<Guid>();

    using var answered = await http.PutAsJsonAsync($"/rooms/{roomId}/answer", new
    {
        BobPublicKey = bob.PublicKey
    });
    answered.EnsureSuccessStatusCode();

    var bobRoom = await answered.Content.ReadFromJsonAsync<RoomExchange>() ?? throw new InvalidOperationException("Сервер не вернул данные комнаты.");

    byte[] bobSecret = bob.ComputeSharedSecret(bobRoom.AlicePublicKey);
    byte[] bobKey = HKDF.DeriveKey(
        HashAlgorithmName.SHA256, bobSecret, 16, bobRoom.Salt, info);

    var aliceRoom = await http.GetFromJsonAsync<RoomExchange>($"/rooms/{roomId}") ?? throw new InvalidOperationException("Ошибка: сервер не вернул данные комнаты.");

    byte[] bobPublicKey = aliceRoom.BobPublicKey ?? throw new InvalidOperationException("Ошибка: боб ещё не ответил.");

    byte[] aliceSecret = alice.ComputeSharedSecret(bobPublicKey);
    byte[] aliceKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, aliceSecret, 16, salt, info);
        
    byte[] bobKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, bobSecret, 16, salt, info);

    if (!CryptographicOperations.FixedTimeEquals(aliceKey, bobKey))
    {
        throw new InvalidOperationException("Ошибка: сеансовые ключи различаются.");
    }

    await CheckDirectionAsync(http, roomId, "bob", sender, receiver, aliceKey, bobKey, "Привет от Алисы!");

    await CheckDirectionAsync(http, roomId, "alice", receiver, sender, bobKey, aliceKey, "Пока от Боба!");

    Console.WriteLine($"{sender.GetType().Name}: двусторонний обмен стабилен!");
}

static async Task CheckDirectionAsync(HttpClient http, Guid roomId, string recipient, IBlockCipher sender, IBlockCipher receiver, byte[] senderKey, byte[] receiverKey, string text)
{
    byte[] message = Encoding.UTF8.GetBytes(text);
    byte[] iv = RandomNumberGenerator.GetBytes(sender.BlockSizeBytes);

    var encryptor = new CipherContext(sender, senderKey, EncryptionMode.Cbc, PaddingScheme.Pkcs7, iv);

    byte[] ciphertext = await encryptor.EncryptAsync(message);

    string mailboxPath = $"/rooms/{roomId}/messages/{recipient}";
    using var sent = await http.PostAsJsonAsync(mailboxPath, new EncryptedMessage(iv, ciphertext));
    sent.EnsureSuccessStatusCode();

    string receivePath = mailboxPath + "/receive";
    using var received = await http.PostAsync(receivePath, content: null);
    received.EnsureSuccessStatusCode();

    if (received.StatusCode == HttpStatusCode.NoContent)
    {
        throw new InvalidOperationException($"Ошибка: очередь {recipient} пуста.");
    }

    var packet = await received.Content.ReadFromJsonAsync<EncryptedMessage>() ?? throw new InvalidOperationException("Сервер не вернул пакет.");

    var decryptor = new CipherContext(
        receiver, receiverKey, EncryptionMode.Cbc, PaddingScheme.Pkcs7, packet.Iv);

    byte[] restored = await decryptor.DecryptAsync(packet.Ciphertext);

    if (!message.SequenceEqual(restored))
    {
        throw new InvalidOperationException($"Ошибка: ошибка дешифрования у {recipient}.");
    }

    using var empty = await http.PostAsync(receivePath, content: null);

    if (empty.StatusCode != HttpStatusCode.NoContent)
        throw new InvalidOperationException($"Очередь {recipient} ещё не пуста.");
}