// Currently that file used to test new features...

using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CryptoLab1;

using System.Net.Http;
using System.Net.Http.Json;

// Camellia & RC5 & DiffieHellman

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

    var bobRoom = await answered.Content.ReadFromJsonAsync<RoomExchange>()
        ?? throw new InvalidOperationException("Сервер не вернул данные комнаты.");

    byte[] bobSecret = bob.ComputeSharedSecret(bobRoom.AlicePublicKey);
    byte[] bobKey = HKDF.DeriveKey(
        HashAlgorithmName.SHA256, bobSecret, 16, bobRoom.Salt, info);

    var aliceRoom = await http.GetFromJsonAsync<RoomExchange>($"/rooms/{roomId}") ?? throw new InvalidOperationException("Ошибка: сервер не вернул данные комнаты.");

    byte[] bobPublicKey = aliceRoom.BobPublicKey ?? throw new InvalidOperationException("Ошибка: боб ещё не ответил.");

    byte[] aliceSecret = alice.ComputeSharedSecret(bobPublicKey);
    byte[] aliceKey = HKDF.DeriveKey(
        HashAlgorithmName.SHA256, aliceSecret, 16, salt, info);
        
    byte[] bobKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, bobSecret, 16, salt, info);

    if (!CryptographicOperations.FixedTimeEquals(aliceKey, bobKey))
        throw new InvalidOperationException("Ошибка: сеансовые ключи различаются.");

    byte[] message = Encoding.UTF8.GetBytes("Test #six-seven.");
    byte[] iv = RandomNumberGenerator.GetBytes(sender.BlockSizeBytes);

    var encryptor = new CipherContext(sender, aliceKey, EncryptionMode.Cbc, PaddingScheme.Pkcs7, iv);

    var decryptor = new CipherContext(receiver, bobKey, EncryptionMode.Cbc, PaddingScheme.Pkcs7, iv);

    byte[] ciphertext = await encryptor.EncryptAsync(message);
    byte[] restored = await decryptor.DecryptAsync(ciphertext);

    if (!message.SequenceEqual(restored))
        throw new InvalidOperationException("Ошибка: сообщение восстановилось с ошибкой.");

    Console.WriteLine($"{sender.GetType().Name}: DH + CBC NICE!");
}