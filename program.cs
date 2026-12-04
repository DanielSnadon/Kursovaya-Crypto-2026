// Currently that file used to test new features...

using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CryptoLab1;

// Camellia & RC5 tests

await CheckCipher(new Rc5(), new Rc5());
await CheckCipher(new Camellia(), new Camellia());

static async Task CheckCipher(IBlockCipher sender, IBlockCipher receiver)
{
    byte[] message = Encoding.UTF8.GetBytes("Six-Seven");
    byte[] key = RandomNumberGenerator.GetBytes(16);
    byte[] iv = RandomNumberGenerator.GetBytes(sender.BlockSizeBytes);

    var encryptor = new CipherContext(
        sender, key, EncryptionMode.Cbc, PaddingScheme.Pkcs7, iv);

    var decryptor = new CipherContext(
        receiver, key, EncryptionMode.Cbc, PaddingScheme.Pkcs7, iv);

    byte[] ciphertext = await encryptor.EncryptAsync(message);
    byte[] restored = await decryptor.DecryptAsync(ciphertext);

    string name = sender.GetType().Name;

    if (!message.SequenceEqual(restored))
        throw new InvalidOperationException($"{name}: байты не совпали!!!");

    Console.WriteLine($"{name}: NICE!");
}