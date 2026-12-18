using System.Security.Cryptography;
using System.Text;

namespace Cluedo.Shared.Security;

/// <summary>
/// Зашифрованный текстовый канал поверх потока (TCP).
/// <para>Рукопожатие: обмен открытыми ключами ECDH (P-256), общий ключ = SHA-256 от общего секрета.</para>
/// <para>Каждое сообщение: AES-256-GCM, строка Base64( nonce[12] | tag[16] | шифртекст ), завершается '\n'.</para>
/// </summary>
public sealed class SecureChannel : IDisposable
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int MaxLineLength = 256 * 1024;

    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly AesGcm _encryptor;
    private readonly AesGcm _decryptor;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private SecureChannel(StreamReader reader, StreamWriter writer, byte[] key)
    {
        _reader = reader;
        _writer = writer;
        _encryptor = new AesGcm(key, TagSize);
        _decryptor = new AesGcm(key, TagSize);
    }

    public static Task<SecureChannel> ConnectAsClientAsync(Stream stream) =>
        HandshakeAsync(stream, isServer: false);

    public static Task<SecureChannel> AcceptAsServerAsync(Stream stream) =>
        HandshakeAsync(stream, isServer: true);

    private static async Task<SecureChannel> HandshakeAsync(Stream stream, bool isServer)
    {
        var encoding = new UTF8Encoding(false);
        var reader = new StreamReader(stream, encoding);
        var writer = new StreamWriter(stream, encoding) { AutoFlush = true, NewLine = "\n" };

        using ECDiffieHellman local = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        string myPublicKey = Convert.ToBase64String(local.ExportSubjectPublicKeyInfo());

        string? peerLine;
        if (isServer)
        {
            peerLine = await reader.ReadLineAsync();
            await writer.WriteLineAsync(myPublicKey);
        }
        else
        {
            await writer.WriteLineAsync(myPublicKey);
            peerLine = await reader.ReadLineAsync();
        }

        if (string.IsNullOrEmpty(peerLine) || peerLine.Length > 4096)
        {
            throw new IOException("Рукопожатие не выполнено: не получен открытый ключ.");
        }

        try
        {
            using ECDiffieHellman peer = ECDiffieHellman.Create();
            peer.ImportSubjectPublicKeyInfo(Convert.FromBase64String(peerLine), out _);
            byte[] key = local.DeriveKeyFromHash(peer.PublicKey, HashAlgorithmName.SHA256);
            return new SecureChannel(reader, writer, key);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new IOException("Рукопожатие не выполнено: некорректный ключ.", ex);
        }
    }

    /// <summary>Шифрует и отправляет одну строку. Потокобезопасно.</summary>
    public async Task SendAsync(string plainText)
    {
        await _sendLock.WaitAsync();
        try
        {
            string line = Encrypt(plainText);
            await _writer.WriteLineAsync(line);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Читает и расшифровывает одну строку. Возвращает null, если собеседник закрыл соединение.</summary>
    public async Task<string?> ReceiveAsync()
    {
        string? line = await _reader.ReadLineAsync();
        if (line is null)
        {
            return null;
        }

        if (line.Length > MaxLineLength)
        {
            throw new InvalidDataException("Сообщение слишком длинное.");
        }

        return Decrypt(line);
    }

    private string Encrypt(string plainText)
    {
        byte[] plain = Encoding.UTF8.GetBytes(plainText);
        byte[] frame = new byte[NonceSize + TagSize + plain.Length];

        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] tag = new byte[TagSize];
        byte[] cipher = new byte[plain.Length];

        _encryptor.Encrypt(nonce, plain, cipher, tag);

        Buffer.BlockCopy(nonce, 0, frame, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, frame, NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, frame, NonceSize + TagSize, cipher.Length);

        return Convert.ToBase64String(frame);
    }

    private string Decrypt(string line)
    {
        byte[] frame;
        try
        {
            frame = Convert.FromBase64String(line);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("Некорректный формат сообщения.", ex);
        }

        if (frame.Length < NonceSize + TagSize)
        {
            throw new InvalidDataException("Сообщение слишком короткое.");
        }

        byte[] nonce = new byte[NonceSize];
        byte[] tag = new byte[TagSize];
        byte[] cipher = new byte[frame.Length - NonceSize - TagSize];
        byte[] plain = new byte[cipher.Length];

        Buffer.BlockCopy(frame, 0, nonce, 0, NonceSize);
        Buffer.BlockCopy(frame, NonceSize, tag, 0, TagSize);
        Buffer.BlockCopy(frame, NonceSize + TagSize, cipher, 0, cipher.Length);

        // При подмене данных бросает CryptographicException.
        _decryptor.Decrypt(nonce, cipher, tag, plain);

        return Encoding.UTF8.GetString(plain);
    }

    public void Dispose()
    {
        _reader.Dispose();
        _writer.Dispose();
        _encryptor.Dispose();
        _decryptor.Dispose();
        _sendLock.Dispose();
    }
}
